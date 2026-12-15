using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.IntegrationTests.Shared;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.Cron.IntegrationTests.Tests;

/// <summary>
/// Exercises the Cron host's actual email delivery: the outbox delivery job claims a row, the dispatcher
/// mints the token lazily and renders the template, and the SMTP provider hands it to Mailpit. These are
/// the behaviours that used to live (wrongly) in the API integration tests.
/// </summary>
// Serialized with the other classes that touch the outbox: a delivery run claims every due row in the shared
// database under FOR UPDATE, which would make EmailOutboxQueryTests' FOR UPDATE SKIP LOCKED read skip its rows
// or deliver them first.
[NotInParallel("email-outbox")]
public sealed partial class EmailOutboxDeliveryTests
{
    [ClassDataSource<CronApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required CronApplicationFactory Factory { get; init; }

    [Test]
    public async Task PasswordReset_IsDelivered_AndEmailedCodeMatchesStoredHash()
    {
        var email = UniqueNames.Email("cron-pwreset");
        using var mailpit = Factory.CreateMailpitHelper();

        var (userId, stamp) = await AddUserAsync(email, "Reset User");
        var (resetId, _) = await AddPendingResetAsync(userId, stamp, email, "Reset User");

        await Factory.RunDeliveryAsync();

        // The email was delivered to the user.
        var message = await mailpit.WaitForMessageAsync(email);
        await Assert.That(message).IsNotNull();

        // The outbox row is now terminal Sent.
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == email);
            await Assert.That(row.Status).IsEqualTo(EmailStatus.Sent);

            // The code was minted at send time: the one in the link must hash to the value now stored on
            // the reset row (which is exactly what the API checks), and the link must name this reset.
            var full = await mailpit.GetMessageAsync(message!.Id);
            var (linkId, code) = ExtractFlowLink(full!.Html, "/reset-password");
            await Assert.That(linkId).IsEqualTo(resetId);

            var reset = await db.UserPasswordResets.AsNoTracking().SingleAsync(r => r.Id == resetId);
            await Assert.That(reset.CodeHash).IsEqualTo(MailCode.Hash(resetId, code));
            await Assert.That(full.Html).Contains(code);
        }
    }

    [Test]
    public async Task EmailChangeNotice_IsDelivered_ToOldAddress_WithoutAToken()
    {
        var oldEmail = UniqueNames.Email("cron-notice-old");
        var newEmail = UniqueNames.Email("cron-notice-new");
        using var mailpit = Factory.CreateMailpitHelper();

        // The change notice is self-contained (no token, no row to load): just enqueue and deliver.
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            db.EmailOutbox.Add(EmailOutboxMessage.ForEmailChangeNotice(newEmail, oldEmail, "Notice User"));
            await db.SaveChangesAsync();
        }

        await Factory.RunDeliveryAsync();

        var message = await mailpit.WaitForMessageAsync(oldEmail);
        await Assert.That(message).IsNotNull();

        var full = await mailpit.GetMessageAsync(message!.Id);
        await Assert.That(full!.Html).Contains(newEmail);
        await Assert.That(full.Html).DoesNotContain("token=");
    }

    [Test]
    public async Task EmailVerification_IsDelivered_ToNewAddress_AndEmailedCodeMatchesStoredHash()
    {
        var oldEmail = UniqueNames.Email("cron-verify-old");
        var newEmail = UniqueNames.Email("cron-verify-new");
        using var mailpit = Factory.CreateMailpitHelper();

        var (userId, stamp) = await AddUserAsync(oldEmail, "Verify User");
        var change = new UserEmailChange
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            OldEmail = oldEmail,
            NewEmail = newEmail,
            CodeHash = MailCode.Hash(Guid.NewGuid(), MailCode.Generate()),
            FailedAttempts = 3,
            SecurityStampAtCreate = stamp,
            CreatedAt = DateTime.UtcNow
        };
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            db.UserEmailChanges.Add(change);
            db.EmailOutbox.Add(EmailOutboxMessage.ForEmailVerification(change.Id, userId, newEmail, "Verify User"));
            await db.SaveChangesAsync();
        }

        await Factory.RunDeliveryAsync();

        var message = await mailpit.WaitForMessageAsync(newEmail);
        await Assert.That(message).IsNotNull();

        // The code is minted at send time: the one in the link must hash to the value now stored on the change
        var full = await mailpit.GetMessageAsync(message!.Id);
        var (linkId, code) = ExtractFlowLink(full!.Html, "/verify-email");
        await Assert.That(linkId).IsEqualTo(change.Id);

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var stored = await db.UserEmailChanges.AsNoTracking().SingleAsync(c => c.Id == change.Id);
            await Assert.That(stored.CodeHash).IsEqualTo(MailCode.Hash(change.Id, code));
            // A new code starts with all its attempts.
            await Assert.That(stored.FailedAttempts).IsEqualTo(0);

            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == newEmail);
            await Assert.That(row.Status).IsEqualTo(EmailStatus.Sent);
        }
    }

    [Test]
    public async Task PasswordReset_NewerRequest_SupersedesOlder_OnlyNewestDelivered()
    {
        var email = UniqueNames.Email("cron-pwreset-coalesce");
        using var mailpit = Factory.CreateMailpitHelper();

        var (userId, stamp) = await AddUserAsync(email, "Coalesce User");

        // Two pending resets for the same user sharing one coalesce key, each committed in its own
        // transaction so they get distinct created_at timestamps - exactly as two separate API requests
        // would. Both are pending before delivery runs; the newest must win, the older is superseded.
        var (_, olderOutboxId) = await AddPendingResetAsync(userId, stamp, email, "Coalesce User");
        var (_, newerOutboxId) = await AddPendingResetAsync(userId, stamp, email, "Coalesce User");

        await Factory.RunDeliveryAsync();

        // Exactly one email is delivered: wait for the first to be stored, then count.
        await Assert.That(await mailpit.WaitForMessageAsync(email)).IsNotNull();
        var delivered = await mailpit.SearchByRecipientAsync(email);
        await Assert.That(delivered.Count).IsEqualTo(1);

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var older = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id == olderOutboxId);
            var newer = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id == newerOutboxId);
            await Assert.That(newer.Status).IsEqualTo(EmailStatus.Sent);
            await Assert.That(older.Status).IsEqualTo(EmailStatus.Skipped);
        }
    }

    [Test]
    [Arguments(false)] // Completed, replaced or deleted since this message was queued
    [Arguments(true)] // Still there, but past its lifetime
    public async Task AccountActivation_ForASignupThatCannotBeCompleted_IsSkipped_AndMintsNoCode(bool signupStillExists)
    {
        var email = UniqueNames.Email("cron-activation-dead");
        using var mailpit = Factory.CreateMailpitHelper();

        var pendingSignupId = Guid.CreateVersion7();
        string? seededHash = null;
        if (signupStillExists)
        {
            (pendingSignupId, seededHash) = await AddPendingSignupAsync(email, createdAt: DateTime.UtcNow - Duration.PendingSignupLifetime - TimeSpan.FromMinutes(1));
        }

        Guid outboxId;
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var outbox = EmailOutboxMessage.ForAccountActivation(pendingSignupId, email, "Activation User");
            db.EmailOutbox.Add(outbox);
            await db.SaveChangesAsync();
            outboxId = outbox.Id;
        }

        await Factory.RunDeliveryAsync();

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id == outboxId);
            await Assert.That(row.Status).IsEqualTo(EmailStatus.Skipped);

            if (signupStillExists)
            {
                var pending = await db.PendingSignups.AsNoTracking().SingleAsync(p => p.Id == pendingSignupId);
                await Assert.That(pending.CodeHash).IsEqualTo(seededHash);
                await Assert.That(pending.CodeSentAt).IsNull();
            }
        }

        await Assert.That((await mailpit.SearchByRecipientAsync(email)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task AccountActivation_IsDelivered_AndEmailedCodeMatchesStoredHash()
    {
        var email = UniqueNames.Email("cron-activation");
        using var mailpit = Factory.CreateMailpitHelper();

        var (pendingSignupId, seededHash) = await AddPendingSignupAsync(email, failedAttempts: 3);
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            db.EmailOutbox.Add(EmailOutboxMessage.ForAccountActivation(pendingSignupId, email, "Activation User"));
            await db.SaveChangesAsync();
        }

        await Factory.RunDeliveryAsync();

        var message = await mailpit.WaitForMessageAsync(email);
        await Assert.That(message).IsNotNull();

        // The mail carries the code to type in, and a link with the same code for the page that completes
        // the signup only in the browser that holds it.
        var full = await mailpit.GetMessageAsync(message!.Id);
        var code = Regex.Match(full!.Html, @">\s*([A-Z0-9]{4}-[A-Z0-9]{4})\s*<").Groups[1].Value;
        await Assert.That(code).IsNotEmpty();
        await Assert.That(ExtractFlowLink(full.Html, "/activate")).IsEqualTo((pendingSignupId, code));

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var pending = await db.PendingSignups.AsNoTracking().SingleAsync(p => p.Id == pendingSignupId);
            await Assert.That(pending.CodeHash).IsNotEqualTo(seededHash);
            await Assert.That(pending.CodeHash).IsEqualTo(MailCode.Hash(pendingSignupId, code));
            await Assert.That(pending.CodeSentAt).IsNotNull();
            // A new code starts with all its attempts.
            await Assert.That(pending.FailedAttempts).IsEqualTo(0);
        }
    }

    // --- Helpers ---

    private async Task<(Guid PendingSignupId, string SeededHash)> AddPendingSignupAsync(string email, DateTime? createdAt = null, int failedAttempts = 0)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var pending = new PendingSignup
        {
            Id = Guid.CreateVersion7(),
            Email = email,
            Username = "activation" + Guid.NewGuid().ToString("N")[..8],
            PasswordHash = HashingUtils.HashPassword("SeedPassword123#"),
            CodeHash = HashingUtils.HashToken(CryptoUtils.RandomString(AuthConstants.GeneratedTokenLength)),
            FailedAttempts = failedAttempts,
            CreatedAt = createdAt ?? DateTime.UtcNow
        };
        db.PendingSignups.Add(pending);
        await db.SaveChangesAsync();

        return (pending.Id, pending.CodeHash);
    }

    private async Task<(Guid UserId, Guid Stamp)> AddUserAsync(string email, string name)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            Email = email,
            PasswordHash = HashingUtils.HashPassword("SeedPassword123#"),
            SecurityStamp = Guid.CreateVersion7(),
            CreatedAt = DateTime.UtcNow,
            ActivatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (user.Id, user.SecurityStamp);
    }

    /// <summary>Seeds a reset and its outbox row in their own transaction.</summary>
    private async Task<(Guid ResetId, Guid OutboxId)> AddPendingResetAsync(Guid userId, Guid stamp, string email, string name)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var reset = new UserPasswordReset
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            CodeHash = MailCode.Hash(Guid.NewGuid(), MailCode.Generate()),
            SecurityStampAtCreate = stamp,
            CreatedAt = DateTime.UtcNow
        };
        var outbox = EmailOutboxMessage.ForPasswordReset(reset.Id, userId, email, name);
        db.UserPasswordResets.Add(reset);
        db.EmailOutbox.Add(outbox);
        await db.SaveChangesAsync();
        return (reset.Id, outbox.Id);
    }

    /// <summary>The flow id and code a mail's link to <paramref name="path"/> carries in its fragment.</summary>
    private static (Guid Id, string Code) ExtractFlowLink(string html, string path)
    {
        // HtmlEncoder may write the = and the & as character references.
        var match = Regex.Match(html, Regex.Escape(path) + @"#id(?:=|&#x3D;|&#61;)([0-9a-fA-F\-]{36})(?:&|&amp;|&#x26;|&#38;)code(?:=|&#x3D;|&#61;)([A-Z0-9]{4}-[A-Z0-9]{4})");
        return match.Success ? (Guid.Parse(match.Groups[1].Value), match.Groups[2].Value) : (Guid.Empty, "");
    }
}
