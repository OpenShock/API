using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class AccountAuthenticatedTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Get Self ---

    [Test]
    public async Task GetSelf_ReturnsCurrentUserInfo_WithoutLegacyWrapper()
    {
        var username = TestHelper.UniqueUsername("accself");
        var email = TestHelper.UniqueEmail("acc-self");
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, email, Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.GetAsync("/1/account");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        await Assert.That(root.TryGetProperty("data", out _)).IsFalse();
        await Assert.That(root.GetProperty("id").GetGuid()).IsEqualTo(user.Id);
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo(username);
        await Assert.That(root.GetProperty("email").GetString()).IsEqualTo(email);
        await Assert.That(root.GetProperty("hasPassword").GetBoolean()).IsTrue();
        await Assert.That(root.TryGetProperty("image", out _)).IsTrue();
        await Assert.That(root.TryGetProperty("roles", out _)).IsTrue();
    }

    [Test]
    public async Task GetSelf_WithApiToken_ReturnsUserInfo()
    {
        var username = TestHelper.UniqueUsername("accselfapi");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, username, TestHelper.UniqueEmail("acc-self-api"), Password);
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId, "AccountSelfApiToken");
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        var response = await client.GetAsync("/1/account");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("name").GetString()).IsEqualTo(username);
    }

    // --- Change Password ---

    [Test]
    public async Task ChangePassword_Success_NewPasswordSignsIn_AndTheOldOneNoLonger()
    {
        var email = TestHelper.UniqueEmail("chg-pwd");
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("chgpwd"), email, "OldPassword123#");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/password", TestHelper.JsonContent(new
        {
            currentPassword = "OldPassword123#",
            newPassword = "NewPassword456#"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var loginClient = WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        await Assert.That((await PendingSignupHelper.PostLoginAsync(loginClient, email, "NewPassword456#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PendingSignupHelper.PostLoginAsync(loginClient, email, "OldPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task ChangePassword_WrongCurrentPassword_Returns403()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("chgpwdbad"), TestHelper.UniqueEmail("chg-pwd-bad"), "CorrectPassword123#");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/password", TestHelper.JsonContent(new
        {
            currentPassword = "WrongPassword!",
            newPassword = "NewPassword456#"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    // --- Change Username ---

    [Test]
    public async Task ChangeUsername_Success_RenamesTheAccount()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("oldname"), TestHelper.UniqueEmail("chg-uname"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var newName = TestHelper.UniqueUsername("newname");

        var response = await client.PostAsync("/1/account/username", TestHelper.JsonContent(new
        {
            username = newName
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var self = JsonDocument.Parse(await client.GetStringAsync("/1/account"));
        await Assert.That(self.RootElement.GetProperty("name").GetString()).IsEqualTo(newName);
    }

    [Test]
    public async Task ChangeUsername_Taken_Returns409()
    {
        var takenName = TestHelper.UniqueUsername("takenname");
        await TestHelper.CreateUserInDb(WebApplicationFactory, takenName, TestHelper.UniqueEmail("taken-name"), Password);
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("wantsname"), TestHelper.UniqueEmail("wants-name"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/account/username", TestHelper.JsonContent(new
        {
            username = takenName
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }
}
