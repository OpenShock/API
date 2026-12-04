using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Cross-cutting authorization tests verifying that auth is enforced correctly
/// across different endpoints and auth schemes, and that cross-user isolation works.
/// </summary>
public sealed class AuthorizationTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Unauthenticated requests to protected endpoints ---

    [Test]
    [Arguments("/1/devices")]
    [Arguments("/1/shockers/shared")]
    [Arguments("/1/shares/links")]
    [Arguments("/1/tokens")]
    [Arguments("/1/sessions/self")]
    [Arguments("/1/users/self")]
    [Arguments("/1/account")]
    public async Task ProtectedEndpoint_NoAuth_Returns401(string url)
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync(url);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // --- API Token on session-only endpoints ---

    [Test]
    [Arguments("GET", "/1/sessions/self")]
    [Arguments("GET", "/1/account/profile")]
    [Arguments("POST", "/1/tokens")]
    public async Task ApiToken_OnSessionOnlyEndpoint_Returns401(string method, string url)
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("apitoksess"), UniqueNames.Email("apitoksess"), Password);
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId, "SessionOnlyTest", [.. Enum.GetValues<PermissionType>()]);
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = TestHelper.JsonContent(new { name = "MintedByToken", permissions = new[] { "shockers.use" } });
        }
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.ApiTokens.AnyAsync(t => t.UserId == userId && t.Id != tokenId)).IsFalse();
    }

    // --- Credentials of the wrong kind ---

    [Test]
    public async Task SessionCookie_OnHubOnlyEndpoint_Returns401()
    {
        var user = await CreateUser("sesshub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        // Device self endpoint requires HubToken
        var response = await client.GetAsync("/1/device/self");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task HubToken_OnSessionOnlyEndpoint_Returns401()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("hubwrong"), UniqueNames.Email("hubwrong"), Password);
        var (_, hubToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, userId, "WrongHub");
        using var client = TestHelper.CreateHubTokenClient(WebApplicationFactory, hubToken);

        // Tokens endpoint requires UserSessionCookie, not HubToken
        var response = await client.GetAsync("/1/tokens");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // --- Cross-user isolation: devices ---

    [Test]
    public async Task CrossUser_CannotSeeOtherUsersDevices()
    {
        var user1 = await CreateUser("isoown1");
        var user2 = await CreateUser("isoown2");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user1.Id, "PrivateHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user2.SessionToken);

        var response = await client.GetAsync($"/1/devices/{deviceId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task CrossUser_CannotEditOtherUsersDevices()
    {
        var user1 = await CreateUser("isoedit1");
        var user2 = await CreateUser("isoedit2");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user1.Id, "SecureHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user2.SessionToken);

        var response = await client.PatchAsync($"/1/devices/{deviceId}", TestHelper.JsonContent(new
        {
            name = "Hacked"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await GetDeviceName(deviceId)).IsEqualTo("SecureHub");
    }

    [Test]
    public async Task CrossUser_CannotDeleteOtherUsersDevices()
    {
        var user1 = await CreateUser("isodel1");
        var user2 = await CreateUser("isodel2");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user1.Id, "ProtectedHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user2.SessionToken);

        var response = await client.DeleteAsync($"/1/devices/{deviceId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await GetDeviceName(deviceId)).IsEqualTo("ProtectedHub");
    }

    // --- Cross-user isolation: tokens ---

    [Test]
    public async Task CrossUser_CannotSeeOtherUsersTokens()
    {
        var user1 = await CreateUser("isotok1");
        var user2 = await CreateUser("isotok2");

        // Create a token for user1 via authenticated client
        using var client1 = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user1.SessionToken);
        var createResponse = await client1.PostAsync("/1/tokens", TestHelper.JsonContent(new
        {
            name = "User1Token",
            permissions = new[] { "shockers.use" }
        }));
        var createJson = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createJson);
        var tokenId = createDoc.RootElement.GetProperty("id").GetString();

        // User2 tries to access it
        using var client2 = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user2.SessionToken);
        var response = await client2.GetAsync($"/1/tokens/{tokenId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // --- Session cookie and API token on the same request ---
    // The combo scheme authenticates both credentials, and the action runs as the token's owner, so the
    // token's permissions must bind even when a valid session cookie rides along.

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SessionCookieAndRestrictedApiToken_TokenPermissionMissing_Returns403(bool cookieOfAnotherUser)
    {
        var owner = await CreateUser("combown");
        var cookieUser = cookieOfAnotherUser ? await CreateUser("combxoth") : owner;
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id, "ComboHub");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "NoDevicesEdit", [PermissionType.Shockers_Use]);
        using var client = CreateSessionAndApiTokenClient(cookieUser.SessionToken, rawToken);

        var response = await client.PatchAsync($"/1/devices/{deviceId}", TestHelper.JsonContent(new { name = "Renamed" }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await GetDeviceName(deviceId)).IsEqualTo("ComboHub");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SessionCookieAndPermittedApiToken_ActsAsTheTokensOwner(bool cookieOfAnotherUser)
    {
        var owner = await CreateUser("combok");
        var cookieUser = cookieOfAnotherUser ? await CreateUser("combokoth") : owner;
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id, "ComboOkHub");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "DevicesEdit", [PermissionType.Devices_Edit]);
        using var client = CreateSessionAndApiTokenClient(cookieUser.SessionToken, rawToken);

        // The device belongs to the token's owner, so this only finds it when the token's owner is the acting user.
        var response = await client.PatchAsync($"/1/devices/{deviceId}", TestHelper.JsonContent(new { name = "Renamed" }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await GetDeviceName(deviceId)).IsEqualTo("Renamed");
    }

    [Test]
    public async Task SessionCookieAndApiTokenWithoutDevicesAuth_DoesNotExposeHubToken()
    {
        var owner = await CreateUser("combauth");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id, "ComboAuthHub");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "NoDevicesAuth", [PermissionType.Devices_Edit]);
        using var client = CreateSessionAndApiTokenClient(owner.SessionToken, rawToken);

        var response = await client.GetAsync($"/1/devices/{deviceId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("data").GetProperty("token");
        await Assert.That(token.ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    // --- Invalid session token ---

    [Test]
    public async Task InvalidSessionToken_Returns401()
    {
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, "totally-invalid-session-token-abc123");

        var response = await client.GetAsync("/1/devices");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private HttpClient CreateSessionAndApiTokenClient(string sessionToken, string apiToken)
    {
        var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, sessionToken);
        client.DefaultRequestHeaders.Add(AuthConstants.ApiTokenHeaderName, apiToken);
        return client;
    }

    private async Task<string> GetDeviceName(Guid deviceId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Devices.Where(x => x.Id == deviceId).Select(x => x.Name).SingleAsync();
    }
}
