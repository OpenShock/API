using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class AccountLoginTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private HttpClient CreateClient() => WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    [Test]
    [Arguments("https://openshock.app", true)]
    [Arguments("http://localhost:5173", true)]
    [Arguments("https://ui.example.test:8443", true)]
    [Arguments("https://ui.example.test", false)]
    [Arguments("http://localhost:5174", false)]
    [Arguments("https://other.openshock.app", false)]
    [Arguments("https://openshock.app:8443", false)]
    [Arguments("null", false)]
    public async Task Preflight_OnlyFrontendAllowsCredentials(string origin, bool trusted)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/2/account/login");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        var response = await client.SendAsync(request);
        await Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin").Single()).IsEqualTo(trusted ? origin : "*");
        await Assert.That(response.Headers.Contains("Access-Control-Allow-Credentials")).IsEqualTo(trusted);
    }

    [Test]
    public async Task UntrustedOrigin_WithSessionCookie_IsRejectedBeforeDispatch()
    {
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://other.openshock.app");
        client.DefaultRequestHeaders.Add("Cookie", $"{AuthConstants.UserSessionCookieName}=test");
        var response = await client.GetAsync("/1/devices");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Authorization.Origin.NotTrusted");
    }

    [Test]
    [Arguments("http://localhost:5173")]
    [Arguments("https://ui.example.test:8443")]
    public async Task ConfiguredFrontend_CanLoginAndUseSession(string origin)
    {
        var email = UniqueNames.Email("origin-login");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("originlogin"), email, Password);
        using var client = CreateClient();
        client.DefaultRequestHeaders.Add("Origin", origin);
        var login = await PostLoginAsync(client, email, Password);
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(x => x.StartsWith(AuthConstants.UserSessionCookieName + "="));
        client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        var response = await client.GetAsync("/1/devices");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin").Single()).IsEqualTo(origin);
        await Assert.That(response.Headers.GetValues("Access-Control-Allow-Credentials").Single()).IsEqualTo("true");
    }

    // --- V2 Login ---

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task V2Login_Success_ReturnsTheAccount_AndSetsTheSessionCookie(bool byEmail)
    {
        var username = UniqueNames.Username("loginv2");
        var email = UniqueNames.Email("login-v2");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, username, email, Password);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, byEmail ? email : username, Password);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("accountId").GetGuid()).IsEqualTo(userId);
        await Assert.That(doc.RootElement.GetProperty("accountName").GetString()).IsEqualTo(username);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsTrue();
    }

    [Test]
    public async Task V2Login_InvalidTurnstile_Returns403()
    {
        var email = UniqueNames.Email("login-v2-turnstile");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("loginv2ts"), email, Password);

        using var client = CreateClient();
        var response = await client.PostAsync("/2/account/login", TestHelper.JsonContent(new
        {
            usernameOrEmail = email,
            password = Password,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Turnstile.Invalid");
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();
    }

    [Test]
    public async Task V2Login_InvalidCredentials_Returns401()
    {
        var email = UniqueNames.Email("login-v2-bad");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("loginv2bad"), email, Password);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, "WrongPassword123#");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();
    }

    // --- Unactivated account ---

    // Told apart from wrong credentials, and only once the password is right.
    [Test]
    public async Task V2Login_UnactivatedAccount_CorrectPassword_ReturnsNotActivated_AndNoSession()
    {
        var email = UniqueNames.Email("login-notactivated");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("loginnotactivated"), email, Password, activated: false);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();

        var wrongPassword = await PostLoginAsync(client, email, "WrongPassword123#");
        await Assert.That(await wrongPassword.Content.ReadAsStringAsync()).DoesNotContain("Account.AccountNotActivated");
    }

    // --- Logout ---

    [Test]
    public async Task Logout_EndsTheSession_AndRemovesTheCookie()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("logoutuser"), UniqueNames.Email("logout-user"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        await Assert.That((await client.GetAsync("/1/account")).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await client.PostAsync("/1/account/logout", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(DeletesCookie(response, AuthConstants.UserSessionCookieName)).IsTrue();
        await Assert.That((await client.GetAsync("/1/account")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        // Idempotent: without a session there is nothing to end, and the cookie is still removed.
        using var anonymous = CreateClient();
        var again = await anonymous.PostAsync("/1/account/logout", null);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(DeletesCookie(again, AuthConstants.UserSessionCookieName)).IsTrue();
    }
}
