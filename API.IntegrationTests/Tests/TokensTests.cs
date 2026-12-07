using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class TokensTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Create Token ---

    [Test]
    public async Task CreateToken_ReturnedSecretAuthenticatesWithTheRequestedPermissions()
    {
        var user = await CreateUser("tokcreate");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/tokens", TestHelper.JsonContent(new
        {
            name = "MyToken",
            permissions = new[] { "shockers.use", "devices.edit" }
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tokenId = created.RootElement.GetProperty("id").GetGuid();
        var secret = created.RootElement.GetProperty("token").GetString()!;

        using var tokenClient = TestHelper.CreateApiTokenClient(WebApplicationFactory, secret);
        var self = await tokenClient.GetAsync("/1/tokens/self");

        await Assert.That(self.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await self.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("id").GetGuid()).IsEqualTo(tokenId);
        await Assert.That(doc.RootElement.GetProperty("name").GetString()).IsEqualTo("MyToken");
        await Assert.That(ReadPermissions(doc.RootElement)).IsEquivalentTo(new[] { "shockers.use", "devices.edit" });
    }

    // --- Create Token V2 (shocker control) ---

    private static object ShockerControlBody(bool paused = false) => new
    {
        paused,
        intensity = new { min = 0, max = 100, mode = "Clamp" },
        duration = new { min = 300, max = 65535, mode = "Clamp" }
    };

    [Test]
    public async Task CreateTokenV2_CustomShockerControl_RoundTrips()
    {
        var user = await CreateUser("tokv2custom");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var createResponse = await client.PostAsync("/2/tokens", TestHelper.JsonContent(new
        {
            name = "CustomToken",
            permissions = new[] { "shockers.use" },
            shockerControl = new
            {
                paused = true,
                intensity = new { min = 10, max = 50, mode = "Lerp" },
                duration = new { min = 500, max = 2000, mode = "Clamp" }
            }
        }));

        await Assert.That(createResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var createJson = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createJson);
        var tokenId = createDoc.RootElement.GetProperty("id").GetString();

        // Read it back via v2 GET and confirm the configuration persisted.
        var getResponse = await client.GetAsync($"/2/tokens/{tokenId}");
        var json = await getResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var sc = doc.RootElement.GetProperty("shockerControl");
        await Assert.That(sc.GetProperty("paused").GetBoolean()).IsTrue();
        await Assert.That(sc.GetProperty("intensity").GetProperty("min").GetInt32()).IsEqualTo(10);
        await Assert.That(sc.GetProperty("intensity").GetProperty("max").GetInt32()).IsEqualTo(50);
        await Assert.That(sc.GetProperty("intensity").GetProperty("mode").GetString()).IsEqualTo("Lerp");
        await Assert.That(sc.GetProperty("duration").GetProperty("min").GetInt32()).IsEqualTo(500);
        await Assert.That(sc.GetProperty("duration").GetProperty("max").GetInt32()).IsEqualTo(2000);
    }

    // ShockerControlSettings lives in the API project, which no unit test project references, so its
    // IValidatableObject check is covered here.
    [Test]
    [Arguments(80, 20, 300, 65535)]
    [Arguments(0, 100, 2000, 500)]
    public async Task CreateTokenV2_MinGreaterThanMax_Returns400(int intensityMin, int intensityMax, int durationMin, int durationMax)
    {
        var user = await CreateUser("tokv2minmax");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/2/tokens", TestHelper.JsonContent(new
        {
            name = "BadToken",
            permissions = new[] { "shockers.use" },
            shockerControl = new
            {
                paused = false,
                intensity = new { min = intensityMin, max = intensityMax, mode = "Clamp" },
                duration = new { min = durationMin, max = durationMax, mode = "Clamp" }
            }
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.ApiTokens.AnyAsync(t => t.UserId == user.Id)).IsFalse();
    }

    [Test]
    public async Task SetTokenPaused_TogglesAndReturnsState()
    {
        var user = await CreateUser("tokv2pause");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var createResponse = await client.PostAsync("/2/tokens", TestHelper.JsonContent(new
        {
            name = "PauseMe",
            permissions = new[] { "shockers.use" },
            shockerControl = ShockerControlBody(paused: false)
        }));
        var createJson = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createJson);
        var tokenId = createDoc.RootElement.GetProperty("id").GetString();

        // Pause it; the endpoint returns the now-set state.
        var pauseResponse = await client.PatchAsync($"/2/tokens/{tokenId}/paused", TestHelper.JsonContent(new { paused = true }));
        await Assert.That(pauseResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var pauseDoc = JsonDocument.Parse(await pauseResponse.Content.ReadAsStringAsync()))
        {
            await Assert.That(pauseDoc.RootElement.GetProperty("paused").GetBoolean()).IsTrue();
        }

        // Confirm it persisted.
        var getResponse = await client.GetAsync($"/2/tokens/{tokenId}");
        using var getDoc = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        await Assert.That(getDoc.RootElement.GetProperty("shockerControl").GetProperty("paused").GetBoolean()).IsTrue();
    }

    // --- List Tokens ---

    [Test]
    public async Task ListTokens_ReturnsExactlyTheCallersTokens()
    {
        var user = await CreateUser("toklist");
        var other = await CreateUser("toklistother");
        await TestHelper.CreateApiTokenInDb(WebApplicationFactory, other.Id, "OtherUsersToken");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await client.PostAsync("/1/tokens", TestHelper.JsonContent(new { name = "Token1", permissions = new[] { "shockers.use" } }));
        await client.PostAsync("/1/tokens", TestHelper.JsonContent(new { name = "Token2", permissions = new[] { "shockers.use" } }));

        var response = await client.GetAsync("/1/tokens");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = doc.RootElement.EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
        await Assert.That(names).IsEquivalentTo(new[] { "Token1", "Token2" });
    }

    // --- Edit Token ---

    [Test]
    public async Task EditToken_ChangesNameAndPermissions()
    {
        var user = await CreateUser("tokedit");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        // Create
        var createResponse = await client.PostAsync("/1/tokens", TestHelper.JsonContent(new
        {
            name = "OldName",
            permissions = new[] { "shockers.use" }
        }));
        var createJson = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createJson);
        var tokenId = createDoc.RootElement.GetProperty("id").GetString();

        // Edit
        var editResponse = await client.PatchAsync($"/1/tokens/{tokenId}", TestHelper.JsonContent(new
        {
            name = "NewName",
            permissions = new[] { "shockers.use", "shockers.edit" }
        }));

        await Assert.That(editResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var getResponse = await client.GetAsync($"/1/tokens/{tokenId}");
        await Assert.That(getResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("name").GetString()).IsEqualTo("NewName");
        await Assert.That(ReadPermissions(doc.RootElement)).IsEquivalentTo(new[] { "shockers.use", "shockers.edit" });
    }

    // --- Another user's token: not found, and left as it was ---

    [Test]
    public async Task EditToken_OfAnotherUser_Returns404AndLeavesItUnchanged()
    {
        var (tokenId, client) = await CreateOtherUsersTokenAndCallerClient("tokeditx");
        using var _ = client;

        var response = await client.PatchAsync($"/1/tokens/{tokenId}", TestHelper.JsonContent(new
        {
            name = "Hijacked",
            permissions = new[] { "shockers.use", "devices.auth" }
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var token = await GetTokenFromDb(tokenId);
        await Assert.That(token!.Name).IsEqualTo("OwnersToken");
        await Assert.That(token.Permissions).IsEquivalentTo(new[] { PermissionType.Shockers_Use });
    }

    [Test]
    public async Task SetTokenPaused_OfAnotherUser_Returns404AndLeavesItUnpaused()
    {
        var (tokenId, client) = await CreateOtherUsersTokenAndCallerClient("tokpausex");
        using var _ = client;

        var response = await client.PatchAsync($"/2/tokens/{tokenId}/paused", TestHelper.JsonContent(new { paused = true }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await GetTokenFromDb(tokenId))!.ShockerControlPaused).IsFalse();
    }

    [Test]
    public async Task DeleteToken_OfAnotherUser_Returns404AndKeepsIt()
    {
        var (tokenId, client) = await CreateOtherUsersTokenAndCallerClient("tokdelx");
        using var _ = client;

        var response = await client.DeleteAsync($"/1/tokens/{tokenId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await GetTokenFromDb(tokenId)).IsNotNull();
    }

    // --- Delete Token ---

    [Test]
    public async Task DeleteToken_Success()
    {
        var user = await CreateUser("tokdel");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        // Create
        var createResponse = await client.PostAsync("/1/tokens", TestHelper.JsonContent(new
        {
            name = "ToDelete",
            permissions = new[] { "shockers.use" }
        }));
        var createJson = await createResponse.Content.ReadAsStringAsync();
        using var createDoc = JsonDocument.Parse(createJson);
        var tokenId = createDoc.RootElement.GetProperty("id").GetString();

        // Delete
        var deleteResponse = await client.DeleteAsync($"/1/tokens/{tokenId}");
        await Assert.That(deleteResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // Verify it's gone
        var getResponse = await client.GetAsync($"/1/tokens/{tokenId}");
        await Assert.That(getResponse.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // --- Delete Token with API token auth ---

    [Test]
    public async Task DeleteToken_ApiTokenDeletingItself_Succeeds()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("tokdelself"), UniqueNames.Email("tokdelself"), Password);
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId, "DeleteMyself");
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        var response = await client.DeleteAsync($"/1/tokens/{tokenId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await GetTokenFromDb(tokenId)).IsNull();
    }

    [Test]
    public async Task DeleteToken_ApiTokenDeletingAnotherTokenOfItsOwner_Returns403AndKeepsIt()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("tokdelsib"), UniqueNames.Email("tokdelsib"), Password);
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId, "Caller");
        var (siblingId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId, "Sibling");
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        var response = await client.DeleteAsync($"/1/tokens/{siblingId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("ApiToken.CanOnlyDeleteSelf");
        await Assert.That(await GetTokenFromDb(siblingId)).IsNotNull();
    }

    // --- Helpers ---

    [Test]
    public async Task ReportTokens_DeletesTheLeakedTokenAndAnnouncesIt()
    {
        var owner = await CreateUser("tokreportowner");
        var reporter = await CreateUser("tokreporter");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "Leaked");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, reporter.SessionToken);

        var log = WebApplicationFactory.Services.GetRequiredService<IAuthorityChangeLog>();
        var before = await log.MarkAsync();

        var response = await client.PostAsync("/1/tokens/report", TestHelper.JsonContent(new
        {
            turnstileResponse = "valid-token",
            secrets = new[] { rawToken, "not-a-token-anyone-has" }
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.ApiTokens.AnyAsync(t => t.Id == tokenId)).IsFalse();

        // The deleted token's change was announced, which closes connections that are open with the leaked token.
        var announced = (await log.ReadAfterAsync(before, 10_000)).Select(entry => entry.Change).ToArray();
        await Assert.That(announced).Contains(AuthorityChange.ApiToken(tokenId));
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    /// <summary>A token owned by one user, and a session client of another user.</summary>
    private async Task<(Guid TokenId, HttpClient CallerClient)> CreateOtherUsersTokenAndCallerClient(string prefix)
    {
        var ownerId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username(prefix + "own"), UniqueNames.Email(prefix + "own"), Password);
        var (tokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, ownerId, "OwnersToken", [PermissionType.Shockers_Use]);
        var caller = await CreateUser(prefix + "oth");
        return (tokenId, TestHelper.CreateAuthenticatedClient(WebApplicationFactory, caller.SessionToken));
    }

    private async Task<ApiToken?> GetTokenFromDb(Guid tokenId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.ApiTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tokenId);
    }

    private static List<string> ReadPermissions(JsonElement token) =>
        token.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).ToList();
}
