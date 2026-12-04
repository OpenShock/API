using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class DevicesTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task ListDevices_ReturnsOnlyOwnDevices()
    {
        var user = await CreateUser("devlist");
        var other = await CreateUser("devlistoth");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "Mine");
        await TestHelper.CreateDeviceInDb(WebApplicationFactory, other.Id, "Theirs");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var device = (await ListDevices(client)).Single();
        await Assert.That(device.GetProperty("id").GetGuid()).IsEqualTo(deviceId);
        await Assert.That(device.GetProperty("name").GetString()).IsEqualTo("Mine");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CreateDevice_Returns201_AndListsTheNewHub(int version)
    {
        var user = await CreateUser("devcreate");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = version == 1
            ? await client.PostAsync("/1/devices", null)
            : await client.PostAsync("/2/devices", TestHelper.JsonContent(new { name = "My Custom Hub" }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var device = (await ListDevices(client)).Single();
        var name = device.GetProperty("name").GetString();
        if (version == 1) await Assert.That(name).StartsWith("New Hub ");
        else await Assert.That(name).IsEqualTo("My Custom Hub");
    }

    [Test]
    public async Task EditDevice_Rename_Success()
    {
        var user = await CreateUser("devedit");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "OldName");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PatchAsync($"/1/devices/{deviceId}", TestHelper.JsonContent(new
        {
            name = "RenamedHub"
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/devices/{deviceId}"));
        await Assert.That(doc.RootElement.GetProperty("data").GetProperty("name").GetString()).IsEqualTo("RenamedHub");
    }

    [Test]
    public async Task DeleteDevice_Success()
    {
        var user = await CreateUser("devdel");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "ToDelete");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.DeleteAsync($"/1/devices/{deviceId}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var getResponse = await client.GetAsync($"/1/devices/{deviceId}");
        await Assert.That(getResponse.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task RegenerateDeviceToken_OldTokenStopsWorking_NewTokenWorks()
    {
        var user = await CreateUser("devregen");
        var (deviceId, originalToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "RegenHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.PutAsync($"/1/devices/{deviceId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        string newToken;
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            newToken = await db.Devices.Where(x => x.Id == deviceId).Select(x => x.Token).SingleAsync();
        }
        await Assert.That(newToken).IsNotEqualTo(originalToken);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains(newToken);

        using var oldHub = TestHelper.CreateHubTokenClient(WebApplicationFactory, originalToken);
        await Assert.That((await oldHub.GetAsync("/1/device/self")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        using var newHub = TestHelper.CreateHubTokenClient(WebApplicationFactory, newToken);
        await Assert.That((await newHub.GetAsync("/1/device/self")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GetDeviceShockers_ReturnsTheHubsShockers()
    {
        var user = await CreateUser("devshock");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "ShockerHub");
        var (otherDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "OtherHub");
        var shockerId = await CreateShockerInDb(deviceId, maxIntensity: 40);
        await CreateShockerInDb(otherDeviceId, maxIntensity: null);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/devices/{deviceId}/shockers"));
        var shocker = doc.RootElement.GetProperty("data").EnumerateArray().Single();
        await Assert.That(shocker.GetProperty("id").GetGuid()).IsEqualTo(shockerId);
        await Assert.That(shocker.GetProperty("limits").GetProperty("intensity").GetInt32()).IsEqualTo(40);
    }

    [Test]
    public async Task GetDeviceShockers_OtherUsersDevice_Returns404()
    {
        var owner = await CreateUser("devshockown");
        var other = await CreateUser("devshockoth");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id, "PrivateHub");
        await CreateShockerInDb(deviceId, maxIntensity: null);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);

        var response = await client.GetAsync($"/1/devices/{deviceId}/shockers");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private static async Task<JsonElement[]> ListDevices(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/1/devices"));
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(x => x.Clone()).ToArray();
    }

    private async Task<Guid> CreateShockerInDb(Guid deviceId, byte? maxIntensity)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var shockerId = Guid.CreateVersion7();
        db.Shockers.Add(new Shocker
        {
            Id = shockerId,
            Name = "DeviceShocker",
            RfId = 700,
            DeviceId = deviceId,
            Model = ShockerModelType.CaiXianlin,
            MaxIntensity = maxIntensity
        });
        await db.SaveChangesAsync();
        return shockerId;
    }
}
