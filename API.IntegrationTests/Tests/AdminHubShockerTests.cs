using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class AdminHubShockerTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private const string Password = "SecurePassword123#";

    [Test]
    public async Task GetHub_ReturnsOwnerAndShockers()
    {
        using var admin = await CreateAdminClient("adminlkhub");
        var owner = await CreateOwnerWithHubAndShocker("adminlkhubo");

        using var doc = await GetJson(admin, $"/1/admin/hubs/{owner.HubId}");

        var root = doc.RootElement;
        await Assert.That(root.GetProperty("id").GetGuid()).IsEqualTo(owner.HubId);
        await Assert.That(root.GetProperty("owner").GetProperty("id").GetGuid()).IsEqualTo(owner.UserId);
        await Assert.That(root.GetProperty("shockers")[0].GetProperty("id").GetGuid()).IsEqualTo(owner.ShockerId);
        await Assert.That(root.GetProperty("online").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task GetShocker_ReturnsHubAndOwner()
    {
        using var admin = await CreateAdminClient("adminlkshk");
        var owner = await CreateOwnerWithHubAndShocker("adminlkshko");

        using var doc = await GetJson(admin, $"/1/admin/shockers/{owner.ShockerId}");

        var root = doc.RootElement;
        await Assert.That(root.GetProperty("id").GetGuid()).IsEqualTo(owner.ShockerId);
        await Assert.That(root.GetProperty("hub").GetProperty("id").GetGuid()).IsEqualTo(owner.HubId);
        await Assert.That(root.GetProperty("owner").GetProperty("id").GetGuid()).IsEqualTo(owner.UserId);
    }

    [Test]
    public async Task GetHubAndShocker_Unknown_Return404()
    {
        using var admin = await CreateAdminClient("adminlk404");

        var hub = await admin.GetAsync($"/1/admin/hubs/{Guid.CreateVersion7()}");
        var shocker = await admin.GetAsync($"/1/admin/shockers/{Guid.CreateVersion7()}");

        await Assert.That(hub.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(shocker.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task RenameHubAndShocker_OfAnotherUser_ChangesNames()
    {
        using var admin = await CreateAdminClient("adminlkren");
        var owner = await CreateOwnerWithHubAndShocker("adminlkreno");

        var hub = await admin.PatchAsync($"/1/admin/hubs/{owner.HubId}", TestHelper.JsonContent(new { name = "Renamed hub" }));
        var shocker = await admin.PatchAsync($"/1/admin/shockers/{owner.ShockerId}", TestHelper.JsonContent(new { name = "Renamed shocker" }));

        await Assert.That(hub.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(shocker.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Devices.Where(x => x.Id == owner.HubId).Select(x => x.Name).FirstAsync()).IsEqualTo("Renamed hub");
        await Assert.That(await db.Shockers.Where(x => x.Id == owner.ShockerId).Select(x => x.Name).FirstAsync()).IsEqualTo("Renamed shocker");
    }

    [Test]
    public async Task DeleteShocker_OfAnotherUser_RemovesOnlyTheShocker()
    {
        using var admin = await CreateAdminClient("adminlkdels");
        var owner = await CreateOwnerWithHubAndShocker("adminlkdelso");

        var response = await admin.DeleteAsync($"/1/admin/shockers/{owner.ShockerId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Shockers.AnyAsync(x => x.Id == owner.ShockerId)).IsFalse();
        await Assert.That(await db.Devices.AnyAsync(x => x.Id == owner.HubId)).IsTrue();
    }

    [Test]
    public async Task DeleteHub_OfAnotherUser_RemovesHubAndShockers()
    {
        using var admin = await CreateAdminClient("adminlkdelh");
        var owner = await CreateOwnerWithHubAndShocker("adminlkdelho");

        var response = await admin.DeleteAsync($"/1/admin/hubs/{owner.HubId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Devices.AnyAsync(x => x.Id == owner.HubId)).IsFalse();
        await Assert.That(await db.Shockers.AnyAsync(x => x.Id == owner.ShockerId)).IsFalse();
        await Assert.That(await db.Users.AnyAsync(x => x.Id == owner.UserId)).IsTrue();
    }

    [Test]
    public async Task RotateHubToken_OfAnotherUser_ReplacesTheToken()
    {
        using var admin = await CreateAdminClient("adminlkrot");
        var owner = await CreateOwnerWithHubAndShocker("adminlkroto");
        var before = await HubToken(owner.HubId);

        var response = await admin.PutAsync($"/1/admin/hubs/{owner.HubId}/token", null);
        var unknown = await admin.PutAsync($"/1/admin/hubs/{Guid.CreateVersion7()}/token", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEmpty();
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await HubToken(owner.HubId)).IsNotEqualTo(before);
    }

    private async Task<string> HubToken(Guid hubId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Devices.Where(x => x.Id == hubId).Select(x => x.Token).FirstAsync();
    }

    [Test]
    public async Task ResolveId_IdentifiesUserHubShockerAndApiToken()
    {
        using var admin = await CreateAdminClient("adminlkres");
        var owner = await CreateOwnerWithHubAndShocker("adminlkreso");
        var (apiTokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.UserId);

        using var user = await GetJson(admin, $"/1/admin/resolve/{owner.UserId}");
        await Assert.That(user.RootElement.GetProperty("type").GetString()).IsEqualTo("User");
        await Assert.That(user.RootElement.GetProperty("userId").GetGuid()).IsEqualTo(owner.UserId);
        await Assert.That(user.RootElement.GetProperty("id").GetGuid()).IsEqualTo(owner.UserId);
        await Assert.That(user.RootElement.GetProperty("userName").GetString()).StartsWith("adminlkreso");
        await Assert.That(user.RootElement.GetProperty("displayName").GetString()).StartsWith("adminlkreso");
        await Assert.That(user.RootElement.GetProperty("userEmail").GetString()).Contains("@");
        await Assert.That(user.RootElement.GetProperty("hubId").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(user.RootElement.GetProperty("shockerId").ValueKind).IsEqualTo(JsonValueKind.Null);

        using var hub = await GetJson(admin, $"/1/admin/resolve/{owner.HubId}");
        await Assert.That(hub.RootElement.GetProperty("type").GetString()).IsEqualTo("Hub");
        await Assert.That(hub.RootElement.GetProperty("userId").GetGuid()).IsEqualTo(owner.UserId);
        await Assert.That(hub.RootElement.GetProperty("hubId").GetGuid()).IsEqualTo(owner.HubId);
        await Assert.That(hub.RootElement.GetProperty("shockerId").ValueKind).IsEqualTo(JsonValueKind.Null);

        using var shocker = await GetJson(admin, $"/1/admin/resolve/{owner.ShockerId}");
        await Assert.That(shocker.RootElement.GetProperty("type").GetString()).IsEqualTo("Shocker");
        await Assert.That(shocker.RootElement.GetProperty("displayName").GetString()).IsEqualTo("LookupShocker");
        await Assert.That(shocker.RootElement.GetProperty("userName").GetString()).StartsWith("adminlkreso");
        await Assert.That(shocker.RootElement.GetProperty("userId").GetGuid()).IsEqualTo(owner.UserId);
        await Assert.That(shocker.RootElement.GetProperty("hubId").GetGuid()).IsEqualTo(owner.HubId);
        await Assert.That(shocker.RootElement.GetProperty("shockerId").GetGuid()).IsEqualTo(owner.ShockerId);

        using var apiToken = await GetJson(admin, $"/1/admin/resolve/{apiTokenId}");
        await Assert.That(apiToken.RootElement.GetProperty("type").GetString()).IsEqualTo("ApiToken");
        await Assert.That(apiToken.RootElement.GetProperty("userId").GetGuid()).IsEqualTo(owner.UserId);
    }

    [Test]
    public async Task ResolveId_Unknown_Returns404()
    {
        using var admin = await CreateAdminClient("adminlkres404");

        var response = await admin.GetAsync($"/1/admin/resolve/{Guid.CreateVersion7()}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task NonAdmin_IsRefusedOnLookupAndEditEndpoints()
    {
        var owner = await CreateOwnerWithHubAndShocker("adminlknonadm");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var get = await client.GetAsync($"/1/admin/hubs/{owner.HubId}");
        var delete = await client.DeleteAsync($"/1/admin/hubs/{owner.HubId}");

        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(delete.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Devices.AnyAsync(x => x.Id == owner.HubId)).IsTrue();
    }

    private static async Task<JsonDocument> GetJson(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private sealed record Owner(Guid UserId, string SessionToken, Guid HubId, Guid ShockerId);

    private async Task<Owner> CreateOwnerWithHubAndShocker(string prefix)
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);
        var (hubId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var shockerId = Guid.CreateVersion7();
        db.Shockers.Add(new Shocker
        {
            Id = shockerId,
            Name = "LookupShocker",
            Model = ShockerModelType.CaiXianlin,
            RfId = 1234,
            DeviceId = hubId,
        });
        await db.SaveChangesAsync();

        return new Owner(user.Id, user.SessionToken, hubId, shockerId);
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, [RoleType.Admin]));

        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }
}
