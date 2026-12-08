using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Common.Utils;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Automation tokens lift Turnstile (and rate limits, which the test server disables anyway) for any
/// account except privileged ones, so these tests use an invalid Turnstile response to observe whether
/// a token was honored.
/// </summary>
public sealed class AutomationTokenTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Signup ---

    [Test]
    public async Task Signup_WithTurnstileToken_BypassesTurnstileAndLinksAccount()
    {
        var (tokenId, secret) = await CreateAutomationTokenInDb();
        using var client = CreateAutomationClient(secret);
        var email = UniqueNames.Email("autosignup");

        var response = await PostSignupWithInvalidTurnstileAsync(client, "autosignup", email);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // The signup is linked to the token right away, and the account it becomes carries that over
        // together with the audit entry for the use, whether or not the completing request has the token.
        var pending = (await PendingSignupHelper.FindByEmailAsync(WebApplicationFactory, email)).Single();
        await Assert.That(pending.CreatedByAutomationTokenId).IsEqualTo(tokenId);

        var code = await PendingSignupHelper.MailCodeAsync(WebApplicationFactory, pending.Id);
        using var browser = WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var activated = await PendingSignupHelper.PostActivateAsync(browser, code, PendingSignupHelper.MintSignupBrowserCookie(WebApplicationFactory, pending.Id));
        await Assert.That(activated.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Email == email);
        await Assert.That(user.CreatedByAutomationTokenId).IsEqualTo(tokenId);
        await Assert.That(await HasUsedAuditAsync(db, user.Id)).IsTrue();
    }

    public enum IgnoredTokenCase
    {
        UnknownSecret,
        RateLimitOnlyToken,
        PrivilegedSession,
        PrivilegedApiToken
    }

    // Each case is a different reason the middleware does not honor the header, so Turnstile still applies.
    [Test]
    [Arguments(IgnoredTokenCase.UnknownSecret)]
    [Arguments(IgnoredTokenCase.RateLimitOnlyToken)]
    [Arguments(IgnoredTokenCase.PrivilegedSession)]
    [Arguments(IgnoredTokenCase.PrivilegedApiToken)]
    public async Task Signup_WithTokenThatIsNotHonored_StillRequiresTurnstile(IgnoredTokenCase @case)
    {
        HttpClient client;
        switch (@case)
        {
            case IgnoredTokenCase.UnknownSecret:
                client = CreateAutomationClient(IAutomationTokenService.GenerateSecret());
                break;
            case IgnoredTokenCase.RateLimitOnlyToken:
            {
                var (_, secret) = await CreateAutomationTokenInDb([AutomationTokenType.RateLimit]);
                client = CreateAutomationClient(secret);
                break;
            }
            case IgnoredTokenCase.PrivilegedSession:
            {
                var (_, secret) = await CreateAutomationTokenInDb();
                var staff = await CreateUserWithRoles("autostaffsession", [RoleType.Staff]);
                client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, staff.SessionToken);
                client.DefaultRequestHeaders.Add(AuthConstants.AutomationTokenHeaderName, secret);
                break;
            }
            case IgnoredTokenCase.PrivilegedApiToken:
            {
                var (_, secret) = await CreateAutomationTokenInDb();
                var staff = await CreateUserWithRoles("autostaffapi", [RoleType.Staff]);
                var (_, apiToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, staff.Id);
                client = TestHelper.CreateApiTokenClient(WebApplicationFactory, apiToken);
                client.DefaultRequestHeaders.Add(AuthConstants.AutomationTokenHeaderName, secret);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(@case), @case, null);
        }

        using (client)
        {
            var response = await PostSignupWithInvalidTurnstileAsync(client, "autoignored");

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        }
    }

    [Test]
    public async Task NormalApiToken_TokenIsHonored()
    {
        var (_, secret) = await CreateAutomationTokenInDb();
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("autonormalapi"), UniqueNames.Email("autonormalapi"), Password);
        var (_, apiToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId);

        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, apiToken);
        client.DefaultRequestHeaders.Add(AuthConstants.AutomationTokenHeaderName, secret);

        var response = await PostSignupWithInvalidTurnstileAsync(client, "autonormalapisignup");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // --- Login ---

    [Test]
    public async Task Login_ForNormalAccount_BypassesTurnstileAndAudits()
    {
        var (_, secret) = await CreateAutomationTokenInDb();
        var email = UniqueNames.Email("autologin");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("autologin"), email, Password);
        using var client = CreateAutomationClient(secret);

        var response = await client.PostAsync("/2/account/login", TestHelper.JsonContent(new
        {
            usernameOrEmail = email,
            password = Password,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await HasUsedAuditAsync(db, userId)).IsTrue();
    }

    [Test]
    public async Task Login_ForPrivilegedAccount_Returns403()
    {
        var (_, secret) = await CreateAutomationTokenInDb();
        var admin = await CreateUserWithRoles("autologinadmin", [RoleType.Admin]);
        using var client = CreateAutomationClient(secret);

        var response = await client.PostAsync("/2/account/login", TestHelper.JsonContent(new
        {
            usernameOrEmail = admin.Email,
            password = Password,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        await Assert.That(body).Contains("AutomationToken.NotAllowedForAccount");
    }

    // --- Password reset ---

    [Test]
    public async Task PasswordReset_ForPrivilegedAccount_ReturnsOkWithoutStartingReset()
    {
        var (_, secret) = await CreateAutomationTokenInDb();
        var staff = await CreateUserWithRoles("autoresetstaff", [RoleType.Staff]);
        using var client = CreateAutomationClient(secret);

        var response = await client.PostAsync("/2/account/password-reset", TestHelper.JsonContent(new
        {
            email = staff.Email,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.UserPasswordResets.AnyAsync(r => r.UserId == staff.Id)).IsFalse();
    }

    [Test]
    public async Task PasswordReset_ForNormalAccount_StartsResetAndAudits()
    {
        var (_, secret) = await CreateAutomationTokenInDb();
        var email = UniqueNames.Email("autoreset");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("autoreset"), email, Password);
        using var client = CreateAutomationClient(secret);

        var response = await client.PostAsync("/2/account/password-reset", TestHelper.JsonContent(new
        {
            email,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.UserPasswordResets.AnyAsync(r => r.UserId == userId)).IsTrue();
        await Assert.That(await HasUsedAuditAsync(db, userId)).IsTrue();
    }

    // --- Admin endpoints ---

    [Test]
    public async Task Create_ReturnsWorkingSecret(CancellationToken cancellationToken)
    {
        using var client = await CreateAdminClient("autocreate");

        var response = await client.PostAsync("/1/admin/automationTokens", TestHelper.JsonContent(new
        {
            name = "created-by-test",
            types = new[] { "Turnstile" }
        }), cancellationToken);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var id = json.RootElement.GetProperty("id").GetGuid();
        var secret = json.RootElement.GetProperty("secret").GetString()!;

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IAutomationTokenService>();
        var resolved = await service.ResolveAsync(secret, cancellationToken);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.Id).IsEqualTo(id);
        await Assert.That(resolved.Types).Contains(AutomationTokenType.Turnstile);
    }

    [Test]
    public async Task Rotate_OldSecretStopsResolving(CancellationToken cancellationToken)
    {
        var (tokenId, oldSecret) = await CreateAutomationTokenInDb();
        using var client = await CreateAdminClient("autorotate");

        var response = await client.PostAsync($"/1/admin/automationTokens/{tokenId}/rotate", null, cancellationToken);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var newSecret = json.RootElement.GetProperty("secret").GetString()!;

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IAutomationTokenService>();
        await Assert.That(await service.ResolveAsync(oldSecret, cancellationToken)).IsNull();
        await Assert.That((await service.ResolveAsync(newSecret, cancellationToken))?.Id).IsEqualTo(tokenId);
    }

    [Test]
    public async Task Patch_CleanupRequiresDelay_AndSwitchingOffClearsIt()
    {
        var (tokenId, _) = await CreateAutomationTokenInDb();
        using var client = await CreateAdminClient("autopatch");

        var missingDelay = await client.PatchAsync($"/1/admin/automationTokens/{tokenId}", TestHelper.JsonContent(new
        {
            autoCleanupUsers = true
        }));
        await Assert.That(missingDelay.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        var enable = await client.PatchAsync($"/1/admin/automationTokens/{tokenId}", TestHelper.JsonContent(new
        {
            autoCleanupUsers = true,
            autoCleanupAfter = "01:00:00"
        }));
        await Assert.That(enable.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var disable = await client.PatchAsync($"/1/admin/automationTokens/{tokenId}", TestHelper.JsonContent(new
        {
            autoCleanupUsers = false
        }));
        await Assert.That(disable.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var token = await db.AutomationTokens.AsNoTracking().FirstAsync(t => t.Id == tokenId);
        await Assert.That(token.AutoCleanupUsers).IsFalse();
        await Assert.That(token.AutoCleanupAfter).IsNull();
    }

    [Test]
    public async Task Delete_WithPrivilegedCreatedAccount_Returns409AndKeepsEverything()
    {
        var (tokenId, _) = await CreateAutomationTokenInDb();
        var normalId = await CreateUserCreatedByToken(tokenId, "autodelnormal", []);
        var staffId = await CreateUserCreatedByToken(tokenId, "autodelstaff", [RoleType.Staff]);
        using var client = await CreateAdminClient("autodelete409");

        var response = await client.DeleteAsync($"/1/admin/automationTokens/{tokenId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.AutomationTokens.AnyAsync(t => t.Id == tokenId)).IsTrue();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == normalId)).IsTrue();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == staffId)).IsTrue();
    }

    [Test]
    public async Task Delete_DeletesTokenAndTheAccountsItCreated()
    {
        var (tokenId, _) = await CreateAutomationTokenInDb();
        var createdId = await CreateUserCreatedByToken(tokenId, "autodelcreated", []);
        var unrelatedId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("autodelunrelated"), UniqueNames.Email("autodelunrelated"), Password);
        using var client = await CreateAdminClient("autodelete");

        var log = WebApplicationFactory.Services.GetRequiredService<IAuthorityChangeLog>();
        var before = await log.MarkAsync();

        var response = await client.DeleteAsync($"/1/admin/automationTokens/{tokenId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.AutomationTokens.AnyAsync(t => t.Id == tokenId)).IsFalse();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == createdId)).IsFalse();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == unrelatedId)).IsTrue();

        // The deleted account's change was announced, which closes its open connections. Nothing was announced for
        // the other account.
        var announced = (await log.ReadAfterAsync(before, 10_000)).Select(entry => entry.Change).ToArray();
        await Assert.That(announced).Contains(AuthorityChange.User(createdId));
        await Assert.That(announced).DoesNotContain(AuthorityChange.User(unrelatedId));
    }

    // --- Helpers ---

    /// <summary>Signs up with a Turnstile response the test server rejects, so it only succeeds when an automation token lifts Turnstile.</summary>
    private static Task<HttpResponseMessage> PostSignupWithInvalidTurnstileAsync(HttpClient client, string prefix, string? email = null) =>
        client.PostAsync("/2/account/signup", TestHelper.JsonContent(new
        {
            username = UniqueNames.Username(prefix),
            password = Password,
            email = email ?? UniqueNames.Email(prefix),
            turnstileResponse = "invalid-token"
        }));

    private HttpClient CreateAutomationClient(string secret)
    {
        var client = WebApplicationFactory.CreateClient();
        client.DefaultRequestHeaders.Add(AuthConstants.AutomationTokenHeaderName, secret);
        return client;
    }

    private async Task<(Guid Id, string Secret)> CreateAutomationTokenInDb(List<AutomationTokenType>? types = null)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var secret = IAutomationTokenService.GenerateSecret();
        var id = Guid.CreateVersion7();
        db.AutomationTokens.Add(new AutomationToken
        {
            Id = id,
            Name = "test-token",
            TokenHash = HashingUtils.HashToken(secret),
            Types = types ?? [AutomationTokenType.Turnstile, AutomationTokenType.RateLimit]
        });
        await db.SaveChangesAsync();
        return (id, secret);
    }

    private async Task<AuthenticatedUser> CreateUserWithRoles(string prefix, List<RoleType> roles)
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, roles));

        return user;
    }

    private async Task<Guid> CreateUserCreatedByToken(Guid tokenId, string prefix, List<RoleType> roles)
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.CreatedByAutomationTokenId, tokenId)
            .SetProperty(u => u.Roles, roles));

        return userId;
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await CreateUserWithRoles(prefix, [RoleType.Admin]);
        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }

    private static Task<bool> HasUsedAuditAsync(OpenShockContext db, Guid userId) =>
        db.UserAuditLogs.AnyAsync(l => l.UserId == userId && l.Action == AuditAction.AutomationTokenUsed);
}
