using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Tests for the hub/device-authenticated endpoints (/device/*).
/// These endpoints use Device-Token (HubToken) auth.
/// </summary>
public sealed class DeviceEndpointTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task GetDeviceSelf_ReturnsTheCallingHubAndOnlyItsShockers()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("hubself"),
            UniqueNames.Email("hubself"), "SecurePassword123#");
        var (deviceId, hubToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, userId, "MyHub");
        var (otherDeviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, userId, "OtherHub");
        var shockerId = await CreateShocker(deviceId, 500);
        await CreateShocker(otherDeviceId, 501);

        using var client = TestHelper.CreateHubTokenClient(WebApplicationFactory, hubToken);
        var response = await client.GetAsync("/1/device/self");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("id").GetGuid()).IsEqualTo(deviceId);
        await Assert.That(data.GetProperty("name").GetString()).IsEqualTo("MyHub");
        var shocker = data.GetProperty("shockers").EnumerateArray().Single();
        await Assert.That(shocker.GetProperty("id").GetGuid()).IsEqualTo(shockerId);
        await Assert.That(shocker.GetProperty("rfId").GetInt32()).IsEqualTo(500);
    }

    [Test]
    [Arguments(null)]
    [Arguments("completely-invalid-token")]
    public async Task GetDeviceSelf_MissingOrInvalidToken_Returns401(string? hubToken)
    {
        using var client = hubToken is null
            ? WebApplicationFactory.CreateClient()
            : TestHelper.CreateHubTokenClient(WebApplicationFactory, hubToken);

        var response = await client.GetAsync("/1/device/self");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private async Task<Guid> CreateShocker(Guid deviceId, ushort rfId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var shockerId = Guid.CreateVersion7();
        db.Shockers.Add(new Shocker
        {
            Id = shockerId,
            Name = "HubShocker",
            RfId = rfId,
            DeviceId = deviceId,
            Model = ShockerModelType.CaiXianlin
        });
        await db.SaveChangesAsync();
        return shockerId;
    }
}
