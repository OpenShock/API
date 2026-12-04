using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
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

    // --- V2 Login ---

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task V2Login_Success_ReturnsTheAccount_AndSetsTheSessionCookie(bool byEmail)
    {
        var username = TestHelper.UniqueUsername("loginv2");
        var email = TestHelper.UniqueEmail("login-v2");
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
        var email = TestHelper.UniqueEmail("login-v2-turnstile");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("loginv2ts"), email, Password);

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
        var email = TestHelper.UniqueEmail("login-v2-bad");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("loginv2bad"), email, Password);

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
        var email = TestHelper.UniqueEmail("login-notactivated");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("loginnotactivated"), email, Password, activated: false);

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
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("logoutuser"), TestHelper.UniqueEmail("logout-user"), Password);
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
