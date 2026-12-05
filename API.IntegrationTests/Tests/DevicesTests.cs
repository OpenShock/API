using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.IntegrationTests.Shared;
using StackExchange.Redis;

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

    // --- A change to a hub is announced as an authority change, so the gateways close or update what depends on it ---

    [Test]
    public async Task RegenerateDeviceToken_AnnouncesAnAuthorityChangeForTheHub()
    {
        var user = await CreateUser("devregenann");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "RegenAnnounceHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var (announced, reloads) = await ListenForHubMessages(deviceId);

        await Assert.That((await client.PutAsync($"/1/devices/{deviceId}", null)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        await announced.WaitAsync(TimeSpan.FromSeconds(10));

        // Nothing the hub holds changed, so it is not told to load anything again.
        await Assert.That(reloads()).IsEqualTo(0);
    }

    [Test]
    public async Task RemoveDevice_AnnouncesAnAuthorityChangeForTheHub()
    {
        var user = await CreateUser("devdelann");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "DeleteAnnounceHub");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var (announced, _) = await ListenForHubMessages(deviceId);

        await Assert.That((await client.DeleteAsync($"/1/devices/{deviceId}")).StatusCode).IsEqualTo(HttpStatusCode.OK);

        await announced.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// Listens the way a gateway does: for an authority change naming the hub, and on the hub's own channel.
    /// </summary>
    private async Task<(Task Announced, Func<int> Reloads)> ListenForHubMessages(Guid deviceId)
    {
        var subscriber = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetSubscriber();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloads = 0;

        // The change is in the log; the message only says there is something new in it.
        var log = WebApplicationFactory.Services.GetRequiredService<IAuthorityChangeLog>();
        var from = await log.MarkAsync();
        await subscriber.SubscribeAsync(RedisChannels.AuthorityChanged, (_, _) => _ = Task.Run(async () =>
        {
            var entries = await log.ReadAfterAsync(from, 1000);
            if (entries.Any(entry => entry.Change == AuthorityChange.Device(deviceId))) announced.TrySetResult();
        }));
        await subscriber.SubscribeAsync(RedisChannels.DeviceMessage(deviceId), (_, _) => Interlocked.Increment(ref reloads));

        return (announced.Task, () => Volatile.Read(ref reloads));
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
