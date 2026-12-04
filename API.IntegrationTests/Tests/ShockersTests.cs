using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class ShockersTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task RegisterShocker_ThenGetById_ReturnsIt()
    {
        var user = await CreateUser("shkreg");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "ShkHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PostAsync("/1/shockers", TestHelper.JsonContent(new
        {
            name = "TestShocker",
            rfId = 1234,
            device = deviceId,
            model = "CaiXianlin"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var shockerId = created.RootElement.GetProperty("data").GetGuid();

        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/shockers/{shockerId}"));
        var data = doc.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("name").GetString()).IsEqualTo("TestShocker");
        await Assert.That(data.GetProperty("rfId").GetInt32()).IsEqualTo(1234);
        await Assert.That(data.GetProperty("device").GetGuid()).IsEqualTo(deviceId);
    }

    [Test]
    public async Task EditShocker_Rename_Success()
    {
        var user = await CreateUser("shkedit");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id);
        var shockerId = await CreateShockerInDb(deviceId, "OldShockerName", 200);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PatchAsync($"/1/shockers/{shockerId}", TestHelper.JsonContent(new
        {
            name = "RenamedShocker",
            rfId = 200,
            device = deviceId,
            model = "CaiXianlin"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var shocker = await GetShockerFromDb(shockerId);
        await Assert.That(shocker!.Name).IsEqualTo("RenamedShocker");
    }

    [Test]
    public async Task PauseShocker_PausesAndUnpauses()
    {
        var user = await CreateUser("shkpause");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id);
        var shockerId = await CreateShockerInDb(deviceId, "PauseShocker", 300);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var pauseResponse = await client.PostAsync($"/1/shockers/{shockerId}/pause", TestHelper.JsonContent(new { pause = true }));
        await Assert.That(pauseResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/shockers/{shockerId}")))
            await Assert.That(doc.RootElement.GetProperty("data").GetProperty("isPaused").GetBoolean()).IsTrue();

        var unpauseResponse = await client.PostAsync($"/1/shockers/{shockerId}/pause", TestHelper.JsonContent(new { pause = false }));
        await Assert.That(unpauseResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await GetShockerFromDb(shockerId))!.IsPaused).IsFalse();
    }

    [Test]
    public async Task DeleteShocker_Success()
    {
        var user = await CreateUser("shkdel");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id);
        var shockerId = await CreateShockerInDb(deviceId, "ToDelete", 400);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.DeleteAsync($"/1/shockers/{shockerId}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var getResponse = await client.GetAsync($"/1/shockers/{shockerId}");
        await Assert.That(getResponse.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // --- Another user's shocker or hub ---

    [Test]
    [Arguments("get")]
    [Arguments("edit")]
    [Arguments("pause")]
    [Arguments("delete")]
    public async Task OtherUsersShocker_Returns404_AndIsUnchanged(string operation)
    {
        var owner = await CreateUser("shkxown");
        var attacker = await CreateUser("shkxatk");
        var (ownerDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id);
        var (attackerDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, attacker.Id);
        var shockerId = await CreateShockerInDb(ownerDeviceId, "Victim", 500);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, attacker.SessionToken);

        var response = operation switch
        {
            "get" => await client.GetAsync($"/1/shockers/{shockerId}"),
            // The target hub is the attacker's own, so only the shocker ownership check can reject this
            "edit" => await client.PatchAsync($"/1/shockers/{shockerId}", TestHelper.JsonContent(new
            {
                name = "Stolen", rfId = 500, device = attackerDeviceId, model = "CaiXianlin"
            })),
            "pause" => await client.PostAsync($"/1/shockers/{shockerId}/pause", TestHelper.JsonContent(new { pause = true })),
            "delete" => await client.DeleteAsync($"/1/shockers/{shockerId}"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var shocker = await GetShockerFromDb(shockerId);
        await Assert.That(shocker).IsNotNull();
        await Assert.That(shocker!.Name).IsEqualTo("Victim");
        await Assert.That(shocker.DeviceId).IsEqualTo(ownerDeviceId);
        await Assert.That(shocker.IsPaused).IsFalse();
    }

    [Test]
    public async Task RegisterShocker_OnOtherUsersDevice_Returns404()
    {
        var owner = await CreateUser("shkregxown");
        var attacker = await CreateUser("shkregxatk");
        var (ownerDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, attacker.SessionToken);

        var response = await client.PostAsync("/1/shockers", TestHelper.JsonContent(new
        {
            name = "Planted", rfId = 9999, device = ownerDeviceId, model = "CaiXianlin"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Shockers.AnyAsync(x => x.DeviceId == ownerDeviceId)).IsFalse();
    }

    [Test]
    public async Task EditShocker_MovingOwnShockerOntoOtherUsersDevice_Returns404()
    {
        var owner = await CreateUser("shkmovown");
        var other = await CreateUser("shkmovoth");
        var (ownDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id);
        var (otherDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, other.Id);
        var shockerId = await CreateShockerInDb(ownDeviceId, "Mine", 600);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var response = await client.PatchAsync($"/1/shockers/{shockerId}", TestHelper.JsonContent(new
        {
            name = "Moved", rfId = 600, device = otherDeviceId, model = "CaiXianlin"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var shocker = await GetShockerFromDb(shockerId);
        await Assert.That(shocker!.DeviceId).IsEqualTo(ownDeviceId);
        await Assert.That(shocker.Name).IsEqualTo("Mine");
    }

    // --- Helpers ---

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private async Task<Guid> CreateShockerInDb(Guid deviceId, string name, ushort rfId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var shockerId = Guid.CreateVersion7();
        db.Shockers.Add(new Shocker
        {
            Id = shockerId,
            Name = name,
            RfId = rfId,
            DeviceId = deviceId,
            Model = ShockerModelType.CaiXianlin
        });
        await db.SaveChangesAsync();
        return shockerId;
    }

    private async Task<Shocker?> GetShockerFromDb(Guid shockerId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Shockers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == shockerId);
    }
}
