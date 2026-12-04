using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.Cron.IntegrationTests.Tests;

/// <summary>
/// Exercises the Cron host's actual email delivery: the outbox delivery job claims a row, the dispatcher
/// mints the token lazily and renders the template, and the SMTP provider hands it to Mailpit. These are
/// the behaviours that used to live (wrongly) in the API integration tests.
/// </summary>
// Serialized with EmailOutboxQueryTests: this class's delivery job claims due rows under FOR UPDATE,
// whose held locks would otherwise make the query test's FOR UPDATE SKIP LOCKED read skip its row.
[NotInParallel("email-outbox")]
public sealed partial class EmailOutboxDeliveryTests
{
    [ClassDataSource<CronApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required CronApplicationFactory Factory { get; init; }

    [Test]
    public async Task PasswordReset_IsDelivered_AndEmailedTokenMatchesStoredHash()
    {
        var email = UniqueEmail("cron-pwreset");
        using var mailpit = Factory.CreateMailpitHelper();

        var (userId, stamp) = await AddUserAsync(email, "Reset User");
        var resetId = await AddPendingResetAsync(userId, stamp, email, "Reset User");

        await Factory.RunDeliveryAsync();

        // The email was delivered to the user.
        var message = await mailpit.WaitForMessageAsync(email);
        await Assert.That(message).IsNotNull();

        // The outbox row is now terminal Sent.
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == email);
            await Assert.That(row.Status).IsEqualTo(EmailStatus.Sent);

            // The token was minted lazily at send time: the link in the email must hash to the value now
            // stored on the reset row (which is exactly what the API's redeem endpoint checks).
            var full = await mailpit.GetMessageAsync(message!.Id);
            var token = ExtractResetToken(full!.Html);
            await Assert.That(token).IsNotNull().And.IsNotEmpty();

            var reset = await db.UserPasswordResets.AsNoTracking().SingleAsync(r => r.Id == resetId);
            await Assert.That(HashingUtils.VerifyToken(token!, reset.TokenHash).Verified).IsTrue();
        }
    }

    [Test]
    public async Task EmailChangeNotice_IsDelivered_ToOldAddress_WithoutAToken()
    {
        var oldEmail = UniqueEmail("cron-notice-old");
        var newEmail = UniqueEmail("cron-notice-new");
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
    public async Task PasswordReset_NewerRequest_SupersedesOlder_OnlyNewestDelivered()
    {
        var email = UniqueEmail("cron-pwreset-coalesce");
        using var mailpit = Factory.CreateMailpitHelper();

        var (userId, stamp) = await AddUserAsync(email, "Coalesce User");

        // Two pending resets for the same user sharing one coalesce key, each committed in its own
        // transaction so they get distinct created_at timestamps - exactly as two separate API requests
        // would. Both are pending before delivery runs; the newest must win, the older is superseded.
        var olderOutboxId = await AddPendingResetOutboxAsync(userId, stamp, email, "Coalesce User");
        var newerOutboxId = await AddPendingResetOutboxAsync(userId, stamp, email, "Coalesce User");

        await Factory.RunDeliveryAsync();

        // Exactly one email is delivered.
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
    public async Task AccountActivation_ForASignupThatNoLongerExists_IsSkipped()
    {
        // Completed, replaced or expired since this message was queued: there is nothing to mail a code for.
        var email = UniqueEmail("cron-activation-gone");
        using var mailpit = Factory.CreateMailpitHelper();

        Guid outboxId;
        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var outbox = EmailOutboxMessage.ForAccountActivation(Guid.CreateVersion7(), email, "Activation User");
            db.EmailOutbox.Add(outbox);
            await db.SaveChangesAsync();
            outboxId = outbox.Id;
        }

        await Factory.RunDeliveryAsync();

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Id == outboxId);
            await Assert.That(row.Status).IsEqualTo(EmailStatus.Skipped);
        }

        await Assert.That((await mailpit.SearchByRecipientAsync(email)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task AccountActivation_ForASignupPastItsLifetime_IsSkipped_AndMintsNoCode()
    {
        var email = UniqueEmail("cron-activation-expired");
        using var mailpit = Factory.CreateMailpitHelper();

        var (pendingSignupId, seededHash) = await AddPendingSignupAsync(email, createdAt: DateTime.UtcNow - Duration.PendingSignupLifetime - TimeSpan.FromMinutes(1));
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

            var pending = await db.PendingSignups.AsNoTracking().SingleAsync(p => p.Id == pendingSignupId);
            await Assert.That(pending.CodeHash).IsEqualTo(seededHash);
            await Assert.That(pending.CodeSentAt).IsNull();
        }

        await Assert.That((await mailpit.SearchByRecipientAsync(email)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task AccountActivation_IsDelivered_AndEmailedCodeMatchesStoredHash()
    {
        var email = UniqueEmail("cron-activation");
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

        // The mail carries a code to type in, and nothing to click that would complete the signup.
        var full = await mailpit.GetMessageAsync(message!.Id);
        var code = Regex.Match(full!.Html, @">\s*([A-Z0-9]{4}-[A-Z0-9]{4})\s*<").Groups[1].Value;
        await Assert.That(code).IsNotEmpty();
        await Assert.That(full.Html).DoesNotContain("activate?");

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            var pending = await db.PendingSignups.AsNoTracking().SingleAsync(p => p.Id == pendingSignupId);
            await Assert.That(pending.CodeHash).IsNotEqualTo(seededHash);
            await Assert.That(pending.CodeHash).IsEqualTo(SignupCode.Hash(pendingSignupId, code));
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

    // --- Helpers ---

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

        // Read back the stamp in case the store generated it, so seeded SecurityStampAtCreate matches.
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).FirstAsync();
        return (user.Id, stamp);
    }

    private static UserPasswordReset NewResetRow(Guid userId, Guid stamp) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        TokenHash = HashingUtils.HashToken(CryptoUtils.RandomString(AuthConstants.GeneratedTokenLength)),
        SecurityStampAtCreate = stamp,
        CreatedAt = DateTime.UtcNow
    };

    private async Task<Guid> AddPendingResetAsync(Guid userId, Guid stamp, string email, string name)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var reset = NewResetRow(userId, stamp);
        db.UserPasswordResets.Add(reset);
        db.EmailOutbox.Add(EmailOutboxMessage.ForPasswordReset(reset.Id, userId, email, name));
        await db.SaveChangesAsync();
        return reset.Id;
    }

    /// <summary>Seeds a reset + its outbox row in their own transaction and returns the outbox row id.</summary>
    private async Task<Guid> AddPendingResetOutboxAsync(Guid userId, Guid stamp, string email, string name)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var reset = NewResetRow(userId, stamp);
        var outbox = EmailOutboxMessage.ForPasswordReset(reset.Id, userId, email, name);
        db.UserPasswordResets.Add(reset);
        db.EmailOutbox.Add(outbox);
        await db.SaveChangesAsync();
        return outbox.Id;
    }

    private static string UniqueEmail(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}@test.org";

    private static string? ExtractResetToken(string html)
    {
        var match = ResetLinkRegex().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"/account/password/recover/[0-9a-fA-F\-]+/([A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ResetLinkRegex();
}
