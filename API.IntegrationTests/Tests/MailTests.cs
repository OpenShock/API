using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.Services.Account;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The API's responsibility for transactional email is to write the correct <see cref="EmailOutboxMessage"/>
/// row (and its business row) atomically - it never sends mail. These tests assert exactly that: the right
/// outbox row is enqueued (type, recipient, coalesce key, payload) or, for rejected requests, that nothing
/// is enqueued; and the password-reset and email-change links the Cron host mails are honoured as they
/// should be. Actual delivery, lazy token minting, the emailed-link flows, and newest-wins coalescing are
/// the Cron host's job and are covered by Cron.IntegrationTests. Signing up and activating is covered by
/// <see cref="SignupActivationTests"/>.
/// </summary>
public sealed class MailTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private HttpClient CreateCookielessClient() => WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private async Task<int> CountOutboxAsync(string email)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.EmailOutbox.AsNoTracking().CountAsync(m => m.Recipient == email);
    }

    // --- Password Reset ---

    [Test]
    public async Task V2PasswordReset_EnqueuesResetOutbox()
    {
        var email = UniqueNames.Email("mail-pwreset-v2");
        var username = UniqueNames.Username("mailpwresetv2");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, username, email, "OldPassword123#");

        using var client = WebApplicationFactory.CreateClient();
        var response = await client.PostAsync("/2/account/password-reset", TestHelper.JsonContent(new
        {
            email,
            turnstileResponse = "valid-token"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var reset = await db.UserPasswordResets.AsNoTracking().SingleAsync(r => r.UserId == userId);

        var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == email);
        await Assert.That(row.Type).IsEqualTo(EmailType.PasswordReset);
        await Assert.That(row.Status).IsEqualTo(EmailStatus.Pending);
        await Assert.That(row.CoalesceKey).IsEqualTo(EmailOutboxCoalesceKeys.PasswordReset(userId));
        await Assert.That(row.Payload[EmailOutboxPayloadKeys.PasswordResetId]).IsEqualTo(reset.Id.ToString());
    }

    // A reset only signs sessions out. On an activated account every OAuth link and API token was put there
    // by its owner, so they stay.
    [Test]
    public async Task PasswordResetComplete_ActivatedAccount_KeepsOAuthConnectionsAndApiTokens()
    {
        var email = UniqueNames.Email("mail-pwreset-recovery");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetrecov"), email, "OldPassword123#");
        await AddOAuthConnectionAsync(userId, "discord");
        await AddOAuthConnectionAsync(userId, "google");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId);

        var response = await CompleteSeededPasswordResetAsync(userId);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.UserOAuthConnections.AsNoTracking().CountAsync(c => c.UserId == userId)).IsEqualTo(2);
        await Assert.That(await db.ApiTokens.AsNoTracking().AnyAsync(t => t.Id == tokenId)).IsTrue();

        using var tokenClient = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);
        await Assert.That((await tokenClient.GetAsync("/1/users/self")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // --- An email change is only confirmed from a session of the account that asked for it ---

    [Test]
    public async Task EmailChangeVerify_WithoutSession_Returns401_AndLeavesEmail()
    {
        var (user, token, _) = await CreateUserWithPendingEmailChangeAsync("mail-verify-anon");

        using var client = CreateCookielessClient();
        var response = await client.PostAsync($"/1/account/email-change/verify?token={token}", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    [Test]
    public async Task EmailChangeVerify_FromAnotherAccountsSession_Returns400_AndLeavesEmail()
    {
        var (user, token, _) = await CreateUserWithPendingEmailChangeAsync("mail-verify-other");
        var other = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("mailverifysecond"), UniqueNames.Email("mail-verify-second"), "SecurePassword123#");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);
        var response = await client.PostAsync($"/1/account/email-change/verify?token={token}", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    // The route the verification link used before email-change/verify existed still works, under the same rule.
    [Test]
    [Arguments("/1/account/email-change/verify")]
    [Arguments("/1/account/verify-email")]
    public async Task EmailChangeVerify_FromOwnSession_AppliesChange(string route)
    {
        var (user, token, newEmail) = await CreateUserWithPendingEmailChangeAsync("mail-verify-own");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.PostAsync($"{route}?token={token}", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(newEmail);
    }

    [Test]
    public async Task EmailChangeVerify_AddressHeldByActivatedAccount_Returns409_AndLeavesEmail()
    {
        var (user, token, newEmail) = await CreateUserWithPendingEmailChangeAsync("mail-verify-taken");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailverifytaken"), newEmail, "HolderPassword123#");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.PostAsync($"/1/account/email-change/verify?token={token}", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    private async Task<(AuthenticatedUser User, string Token, string NewEmail)> CreateUserWithPendingEmailChangeAsync(string prefix)
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix.Replace("-", "")), UniqueNames.Email(prefix + "-old"), "SecurePassword123#");
        var newEmail = UniqueNames.Email(prefix + "-new");
        var token = "email-change-" + Guid.NewGuid().ToString("N");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).SingleAsync();
        db.UserEmailChanges.Add(new UserEmailChange
        {
            Id = Guid.CreateVersion7(),
            UserId = user.Id,
            OldEmail = user.Email,
            NewEmail = newEmail,
            TokenHash = HashingUtils.HashToken(token),
            SecurityStampAtCreate = stamp
        });
        await db.SaveChangesAsync();

        return (user, token, newEmail);
    }

    private async Task<string> GetEmailAsync(Guid userId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).SingleAsync();
    }

    [Test]
    public async Task PasswordResetComplete_RevokesExistingSessions()
    {
        var email = UniqueNames.Email("mail-pwreset-sessions");
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("mailpwresetsess"), email, "OldPassword123#");

        var response = await CompleteSeededPasswordResetAsync(user.Id);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var selfResponse = await client.GetAsync("/1/users/self");
        await Assert.That(selfResponse.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // Stands in for the Cron delivery job (which mints the real token), then completes the reset.
    private async Task<(Guid ResetId, string Secret)> SeedPasswordResetAsync(Guid userId)
    {
        const string secret = "test-password-reset-secret";
        var resetId = Guid.CreateVersion7();
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync();
        db.UserPasswordResets.Add(new UserPasswordReset
        {
            Id = resetId,
            UserId = userId,
            TokenHash = HashingUtils.HashToken(secret),
            SecurityStampAtCreate = stamp
        });
        await db.SaveChangesAsync();

        return (resetId, secret);
    }

    private async Task<HttpResponseMessage> CompleteSeededPasswordResetAsync(Guid userId)
    {
        var (resetId, secret) = await SeedPasswordResetAsync(userId);
        return await CompletePasswordResetAsync(resetId, secret);
    }

    private async Task<HttpResponseMessage> CompletePasswordResetAsync(Guid resetId, string secret, string password = "NewPassword123#")
    {
        using var client = WebApplicationFactory.CreateClient();
        return await client.PostAsync($"/1/account/password-reset/{resetId}/complete",
            TestHelper.JsonContent(new { secret, password }));
    }

    private async Task AddOAuthConnectionAsync(Guid userId, string provider)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        db.UserOAuthConnections.Add(new UserOAuthConnection
        {
            UserId = userId,
            ProviderKey = provider,
            ExternalId = Guid.CreateVersion7().ToString(),
            DisplayName = "external"
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task PasswordResetCheck_OnlyTheRightSecretOfAnOpenReset_IsValid()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetcheck"), UniqueNames.Email("mail-pwreset-check"), "OldPassword123#");
        var (resetId, secret) = await SeedPasswordResetAsync(userId);

        using var client = WebApplicationFactory.CreateClient();
        await Assert.That((await client.PostAsync($"/1/account/password-reset/{resetId}/validate", TestHelper.JsonContent(new { secret = $"{secret}" }))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await client.PostAsync($"/1/account/password-reset/{resetId}/validate", TestHelper.JsonContent(new { secret = $"{secret}-wrong" }))).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await client.PostAsync($"/1/account/password-reset/{Guid.CreateVersion7()}/validate", TestHelper.JsonContent(new { secret = $"{secret}" }))).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task PasswordResetComplete_WrongSecret_Returns404_AndKeepsThePassword()
    {
        var email = UniqueNames.Email("mail-pwreset-wrongsecret");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetwrong"), email, "OldPassword123#");
        var (resetId, secret) = await SeedPasswordResetAsync(userId);

        var response = await CompletePasswordResetAsync(resetId, secret + "-wrong");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("PasswordReset.NotFound");
        using var client = CreateCookielessClient();
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "OldPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task PasswordResetComplete_UsedLink_CannotBeUsedAgain()
    {
        var email = UniqueNames.Email("mail-pwreset-reuse");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetreuse"), email, "OldPassword123#");
        var (resetId, secret) = await SeedPasswordResetAsync(userId);

        await Assert.That((await CompletePasswordResetAsync(resetId, secret)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var again = await CompletePasswordResetAsync(resetId, secret, "AnotherPassword123#");
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var client = CreateCookielessClient();
        await Assert.That((await client.PostAsync($"/1/account/password-reset/{resetId}/validate", TestHelper.JsonContent(new { secret = $"{secret}" }))).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "NewPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "AnotherPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // --- Change Email ---

    [Test]
    public async Task ChangeEmail_EnqueuesVerificationAndNotice()
    {
        var oldEmail = UniqueNames.Email("mail-chgemail-notice-old");
        var newEmail = UniqueNames.Email("mail-chgemail-notice-new");
        var username = UniqueNames.Username("mailchgemailnotice");
        const string password = "SecurePassword123#";

        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, oldEmail, password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var initiateResponse = await client.PostAsync("/1/account/email-change", TestHelper.JsonContent(new
        {
            currentPassword = password,
            email = newEmail
        }));
        await Assert.That(initiateResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var change = await db.UserEmailChanges.AsNoTracking().SingleAsync(c => c.UserId == user.Id);

        // Verification to the NEW address: coalesced per user, references the change row by id.
        var verification = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == newEmail);
        await Assert.That(verification.Type).IsEqualTo(EmailType.EmailVerification);
        await Assert.That(verification.Status).IsEqualTo(EmailStatus.Pending);
        await Assert.That(verification.CoalesceKey).IsEqualTo(EmailOutboxCoalesceKeys.EmailVerification(user.Id));
        await Assert.That(verification.Payload[EmailOutboxPayloadKeys.EmailChangeId]).IsEqualTo(change.Id.ToString());

        // Notice to the OLD address: always delivered (no coalesce key), carries the new address as data.
        var notice = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == oldEmail);
        await Assert.That(notice.Type).IsEqualTo(EmailType.EmailChangeNotice);
        await Assert.That(notice.CoalesceKey).IsNull();
        await Assert.That(notice.Payload[EmailOutboxPayloadKeys.NewEmail]).IsEqualTo(newEmail);
    }

    [Test]
    public async Task ChangeEmail_WrongPassword_Returns403_AndEnqueuesNothing()
    {
        var oldEmail = UniqueNames.Email("mail-chgemail-badpwd-old");
        var newEmail = UniqueNames.Email("mail-chgemail-badpwd-new");
        var username = UniqueNames.Username("mailchgemailbadpwd");

        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, oldEmail, "CorrectPassword123#");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/email-change", TestHelper.JsonContent(new
        {
            currentPassword = "WrongPassword!",
            email = newEmail
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var enqueued = await db.EmailOutbox.AsNoTracking()
            .CountAsync(m => m.Recipient == newEmail || m.Recipient == oldEmail);
        await Assert.That(enqueued).IsEqualTo(0);
    }

    [Test]
    public async Task ChangeEmail_Unchanged_Returns400_AndEnqueuesNothing()
    {
        var email = UniqueNames.Email("mail-chgemail-unchanged");
        var username = UniqueNames.Username("mailchgemailunchanged");
        const string password = "SecurePassword123#";

        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, email, password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/email-change", TestHelper.JsonContent(new
        {
            currentPassword = password,
            email
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var enqueued = await db.EmailOutbox.AsNoTracking().CountAsync(m => m.Recipient == email);
        await Assert.That(enqueued).IsEqualTo(0);
    }

    [Test]
    public async Task ChangeEmail_AlreadyInUse_Returns409()
    {
        var takenEmail = UniqueNames.Email("mail-chgemail-taken-existing");
        var ownEmail = UniqueNames.Email("mail-chgemail-taken-own");
        var takenUser = UniqueNames.Username("mailchgemailtaken1");
        var ownUser = UniqueNames.Username("mailchgemailtaken2");
        const string password = "SecurePassword123#";

        await TestHelper.CreateUserInDb(WebApplicationFactory, takenUser, takenEmail, password);
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, ownUser, ownEmail, password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/email-change", TestHelper.JsonContent(new
        {
            currentPassword = password,
            email = takenEmail
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }
}
