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
/// is enqueued; and the password-reset and email-change codes the Cron host mails are honoured as they
/// should be. Actual delivery, lazy code minting, and newest-wins coalescing are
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

        // The browser that asked holds the reset, by the id the mail's link carries.
        var status = await GetPendingPasswordResetAsync(PendingSignupHelper.ReadSetCookie(response, AuthConstants.PasswordResetBrowserSecureCookieName));
        await Assert.That(status.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await status.Content.ReadAsStringAsync()).Contains(reset.Id.ToString());
    }

    // An address without an account gets a cookie just the same, so the response does not tell them apart.
    [Test]
    public async Task V2PasswordReset_UnknownAddress_HoldsAResetAnyway()
    {
        var email = UniqueNames.Email("mail-pwreset-unknown");

        using var client = CreateCookielessClient();
        var response = await client.PostAsync("/2/account/password-reset", TestHelper.JsonContent(new
        {
            email,
            turnstileResponse = "valid-token"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var cookie = PendingSignupHelper.ReadSetCookie(response, AuthConstants.PasswordResetBrowserSecureCookieName);
        await Assert.That((await GetPendingPasswordResetAsync(cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var check = await PostWithCookieAsync("/1/account/password-reset/check", new { code = MailCode.Generate() }, cookie);
        await Assert.That(check.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await check.Content.ReadAsStringAsync()).Contains("PasswordReset.CodeInvalid");
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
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
        var (user, change) = await CreateUserWithPendingEmailChangeAsync("mail-verify-anon");

        using var client = CreateCookielessClient();
        var response = await client.PostAsync("/1/account/email-change/verify", TestHelper.JsonContent(new { id = change.Id, code = change.Code }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    [Test]
    public async Task EmailChangeVerify_FromAnotherAccountsSession_Returns400_AndLeavesEmail()
    {
        var (user, change) = await CreateUserWithPendingEmailChangeAsync("mail-verify-other");
        var other = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("mailverifysecond"), UniqueNames.Email("mail-verify-second"), "SecurePassword123#");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);
        var response = await client.PostAsync("/1/account/email-change/verify", TestHelper.JsonContent(new { id = change.Id, code = change.Code }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Email.VerifyNotFound");
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    // The browser that asked is only told apart, so a link can confirm there right away: the code works from any session of the account.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EmailChangeVerify_FromOwnSession_AppliesChange(bool requestingBrowser)
    {
        var (user, change) = await CreateUserWithPendingEmailChangeAsync("mail-verify-own");
        var flowCookie = requestingBrowser ? PendingSignupHelper.MintFlowBrowserCookie(WebApplicationFactory, BrowserFlow.EmailChange, change.Id) : null;

        var status = await SendAsSessionAsync(user, HttpMethod.Get, "/1/account/email-change", null, flowCookie);
        await Assert.That(status.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var statusBody = await status.Content.ReadAsStringAsync();
        await Assert.That(statusBody).Contains(change.Id.ToString());
        await Assert.That(statusBody).Contains($"\"requestedInThisBrowser\":{(requestingBrowser ? "true" : "false")}");

        var response = await SendAsSessionAsync(user, HttpMethod.Post, "/1/account/email-change/verify", new { id = change.Id, code = change.Code.ToLowerInvariant() }, flowCookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(change.NewEmail);
        await Assert.That(PendingSignupHelper.DeletesCookie(response, AuthConstants.EmailChangeBrowserSecureCookieName)).IsEqualTo(requestingBrowser);
    }

    [Test]
    public async Task EmailChangeVerify_WrongCodes_UseUpTheCode()
    {
        var (user, change) = await CreateUserWithPendingEmailChangeAsync("mail-verify-wrong");

        for (var i = 0; i < MailCode.MaxAttempts; i++)
        {
            var wrong = await SendAsSessionAsync(user, HttpMethod.Post, "/1/account/email-change/verify", new { id = change.Id, code = OtherCode(change.Code) });
            await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await wrong.Content.ReadAsStringAsync()).Contains("Account.Email.CodeInvalid");
        }

        var right = await SendAsSessionAsync(user, HttpMethod.Post, "/1/account/email-change/verify", new { id = change.Id, code = change.Code });
        await Assert.That(right.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    [Test]
    public async Task EmailChangeVerify_AddressHeldByActivatedAccount_Returns409_AndLeavesEmail()
    {
        var (user, change) = await CreateUserWithPendingEmailChangeAsync("mail-verify-taken");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailverifytaken"), change.NewEmail, "HolderPassword123#");

        var response = await SendAsSessionAsync(user, HttpMethod.Post, "/1/account/email-change/verify", new { id = change.Id, code = change.Code });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await GetEmailAsync(user.Id)).IsEqualTo(user.Email);
    }

    private sealed record SeededEmailChange(Guid Id, string Code, string NewEmail);

    // Stands in for the Cron delivery job, which mints the real code.
    private async Task<(AuthenticatedUser User, SeededEmailChange Change)> CreateUserWithPendingEmailChangeAsync(string prefix)
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix.Replace("-", "")), UniqueNames.Email(prefix + "-old"), "SecurePassword123#");
        var change = new SeededEmailChange(Guid.CreateVersion7(), MailCode.Generate(), UniqueNames.Email(prefix + "-new"));

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SecurityStamp).SingleAsync();
        db.UserEmailChanges.Add(new UserEmailChange
        {
            Id = change.Id,
            UserId = user.Id,
            OldEmail = user.Email,
            NewEmail = change.NewEmail,
            CodeHash = MailCode.Hash(change.Id, change.Code),
            SecurityStampAtCreate = stamp
        });
        await db.SaveChangesAsync();

        return (user, change);
    }

    private async Task<HttpResponseMessage> SendAsSessionAsync(AuthenticatedUser user, HttpMethod method, string path, object? body, string? flowCookie = null)
    {
        using var client = CreateCookielessClient();
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = TestHelper.JsonContent(body);
        var cookie = $"{AuthConstants.UserSessionCookieName}={user.SessionToken}";
        request.Headers.Add("Cookie", flowCookie is null ? cookie : $"{cookie}; {flowCookie}");
        return await client.SendAsync(request);
    }

    // A code of the right shape that is not the given one.
    private static string OtherCode(string code)
    {
        string other;
        do other = MailCode.Generate(); while (other == code);
        return other;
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

    private sealed record SeededPasswordReset(Guid Id, string Code, string Cookie);

    // Stands in for the Cron delivery job (which mints the real code), and for the browser that asked.
    private async Task<SeededPasswordReset> SeedPasswordResetAsync(Guid userId)
    {
        var resetId = Guid.CreateVersion7();
        var code = MailCode.Generate();
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync();
        db.UserPasswordResets.Add(new UserPasswordReset
        {
            Id = resetId,
            UserId = userId,
            CodeHash = MailCode.Hash(resetId, code),
            SecurityStampAtCreate = stamp
        });
        await db.SaveChangesAsync();

        return new SeededPasswordReset(resetId, code, PendingSignupHelper.MintFlowBrowserCookie(WebApplicationFactory, BrowserFlow.PasswordReset, resetId));
    }

    private async Task<HttpResponseMessage> CompleteSeededPasswordResetAsync(Guid userId)
    {
        var reset = await SeedPasswordResetAsync(userId);
        return await CompletePasswordResetAsync(reset.Code, reset.Cookie);
    }

    private Task<HttpResponseMessage> CompletePasswordResetAsync(string code, string? cookie, string password = "NewPassword123#")
        => PostWithCookieAsync("/1/account/password-reset/complete", new { code, password }, cookie);

    private async Task<HttpResponseMessage> PostWithCookieAsync(string path, object body, string? cookie)
    {
        using var client = CreateCookielessClient();
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = TestHelper.JsonContent(body) };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> GetPendingPasswordResetAsync(string? cookie)
    {
        using var client = CreateCookielessClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/1/account/password-reset");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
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
    public async Task PasswordResetCheck_OnlyTheRightCode_IsValid()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetcheck"), UniqueNames.Email("mail-pwreset-check"), "OldPassword123#");
        var reset = await SeedPasswordResetAsync(userId);

        await Assert.That((await PostWithCookieAsync("/1/account/password-reset/check", new { code = reset.Code }, reset.Cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PostWithCookieAsync("/1/account/password-reset/check", new { code = OtherCode(reset.Code) }, reset.Cookie)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await PostWithCookieAsync("/1/account/password-reset/check", new { code = reset.Code }, null)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // Without the link's id the code only works for the reset this browser asked for.
    [Test]
    public async Task PasswordResetComplete_CodeAlone_InAnotherBrowser_KeepsThePassword()
    {
        var email = UniqueNames.Email("mail-pwreset-otherbrowser");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetother"), email, "OldPassword123#");
        var reset = await SeedPasswordResetAsync(userId);
        var otherReset = PendingSignupHelper.MintFlowBrowserCookie(WebApplicationFactory, BrowserFlow.PasswordReset, Guid.CreateVersion7());

        await Assert.That((await CompletePasswordResetAsync(reset.Code, null)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await CompletePasswordResetAsync(reset.Code, otherReset)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        using var client = CreateCookielessClient();
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "OldPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // The link names the reset, so whoever opens it can choose to reset in that browser. Another reset that
    // browser holds is left alone.
    [Test]
    public async Task PasswordResetComplete_WithTheLinksId_WorksInAnyBrowser()
    {
        var email = UniqueNames.Email("mail-pwreset-link");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetlink"), email, "OldPassword123#");
        var reset = await SeedPasswordResetAsync(userId);
        var otherReset = PendingSignupHelper.MintFlowBrowserCookie(WebApplicationFactory, BrowserFlow.PasswordReset, Guid.CreateVersion7());

        var check = await PostWithCookieAsync("/1/account/password-reset/check", new { id = reset.Id, code = reset.Code }, null);
        await Assert.That(check.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await PostWithCookieAsync("/1/account/password-reset/complete", new { id = reset.Id, code = reset.Code, password = "NewPassword123#" }, otherReset);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(PendingSignupHelper.DeletesCookie(response, AuthConstants.PasswordResetBrowserSecureCookieName)).IsFalse();

        using var client = CreateCookielessClient();
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "NewPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task PasswordResetComplete_WrongCodes_UseUpTheCode_AndKeepThePassword()
    {
        var email = UniqueNames.Email("mail-pwreset-wrongcode");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetwrong"), email, "OldPassword123#");
        var reset = await SeedPasswordResetAsync(userId);

        for (var i = 0; i < MailCode.MaxAttempts; i++)
        {
            var wrong = await CompletePasswordResetAsync(OtherCode(reset.Code), reset.Cookie);
            await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await wrong.Content.ReadAsStringAsync()).Contains("PasswordReset.CodeInvalid");
        }

        await Assert.That((await CompletePasswordResetAsync(reset.Code, reset.Cookie)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var client = CreateCookielessClient();
        await Assert.That((await PendingSignupHelper.PostLoginAsync(client, email, "OldPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task PasswordResetComplete_UsedCode_CannotBeUsedAgain()
    {
        var email = UniqueNames.Email("mail-pwreset-reuse");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("mailpwresetreuse"), email, "OldPassword123#");
        var reset = await SeedPasswordResetAsync(userId);

        var first = await CompletePasswordResetAsync(reset.Code, reset.Cookie);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(PendingSignupHelper.DeletesCookie(first, AuthConstants.PasswordResetBrowserSecureCookieName)).IsTrue();

        var again = await CompletePasswordResetAsync(reset.Code, reset.Cookie, "AnotherPassword123#");
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var client = CreateCookielessClient();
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

        // This browser is the one that asked, by the id the mail's link carries.
        var flowCookie = PendingSignupHelper.ReadSetCookie(initiateResponse, AuthConstants.EmailChangeBrowserSecureCookieName);
        var status = await SendAsSessionAsync(user, HttpMethod.Get, "/1/account/email-change", null, flowCookie);
        var statusBody = await status.Content.ReadAsStringAsync();
        await Assert.That(statusBody).Contains(change.Id.ToString());
        await Assert.That(statusBody).Contains("\"requestedInThisBrowser\":true");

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
