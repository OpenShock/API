using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class ShockerPermissionsTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task SetLimits_ShowsUpOnShocker()
    {
        var user = await CreateUser("limset");
        var shockerId = await CreateShocker(WebApplicationFactory, user.Id, "Limited");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await SetLimits(client, shockerId, 40, 2000);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/shockers/{shockerId}"));
        var limits = doc.RootElement.GetProperty("data").GetProperty("limits");
        await Assert.That(limits.GetProperty("intensity").GetInt32()).IsEqualTo(40);
        await Assert.That(limits.GetProperty("duration").GetInt32()).IsEqualTo(2000);

        response = await SetLimits(client, shockerId, null, null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var cleared = JsonDocument.Parse(await client.GetStringAsync($"/1/shockers/{shockerId}"));
        var clearedLimits = cleared.RootElement.GetProperty("data").GetProperty("limits");
        await Assert.That(clearedLimits.GetProperty("intensity").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(clearedLimits.GetProperty("duration").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task SetLimits_OutOfRange_Returns400()
    {
        var user = await CreateUser("limrange");
        var shockerId = await CreateShocker(WebApplicationFactory, user.Id, "Limited");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await Assert.That((await SetLimits(client, shockerId, 101, null)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await SetLimits(client, shockerId, null, 100)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task SetLimits_NotOwner_Returns404()
    {
        var owner = await CreateUser("limowner");
        var other = await CreateUser("limother");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Limited");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);

        var response = await SetLimits(client, shockerId, 10, null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task OwnerControl_IsClampedToShockerLimits()
    {
        var user = await CreateUser("limctl");
        var shockerId = await CreateShocker(WebApplicationFactory, user.Id, "Limited");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        await SetLimits(client, shockerId, 40, 2000);

        var response = await Control(client, shockerId, 90, 5000);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var log = await LastLog(shockerId);
        await Assert.That(log.Intensity).IsEqualTo((byte)40);
        await Assert.That(log.Duration).IsEqualTo(2000u);
    }

    [Test]
    public async Task SharedControl_UsesTighterOfShockerAndShareLimits()
    {
        var owner = await CreateUser("limshowner");
        var recipient = await CreateUser("limshrecip");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Limited");

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.UserShares.Add(new UserShare
            {
                SharedWithUserId = recipient.Id,
                ShockerId = shockerId,
                AllowShock = true,
                AllowVibrate = true,
                AllowSound = true,
                AllowLiveControl = true,
                IsPaused = false,
                MaxIntensity = 60,
                MaxDuration = 1000
            });
            await db.SaveChangesAsync();
        }

        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        await SetLimits(ownerClient, shockerId, 30, 5000);

        using var recipientClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        var response = await Control(recipientClient, shockerId, 90, 8000);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var log = await LastLog(shockerId);
        await Assert.That(log.Intensity).IsEqualTo((byte)30);
        await Assert.That(log.Duration).IsEqualTo(1000u);

        using var doc = JsonDocument.Parse(await recipientClient.GetStringAsync("/1/shockers/shared"));
        var limits = doc.RootElement.GetProperty("data")[0].GetProperty("devices")[0].GetProperty("shockers")[0].GetProperty("limits");
        await Assert.That(limits.GetProperty("intensity").GetInt32()).IsEqualTo(30);
        await Assert.That(limits.GetProperty("duration").GetInt32()).IsEqualTo(1000);
    }

    [Test]
    public async Task SetPermissions_ShowsUpOnShocker()
    {
        var user = await CreateUser("permset");
        var shockerId = await CreateShocker(WebApplicationFactory, user.Id, "Restricted");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await SetPermissions(client, shockerId, shock: false, live: false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/1/shockers/{shockerId}"));
        var permissions = doc.RootElement.GetProperty("data").GetProperty("permissions");
        await Assert.That(permissions.GetProperty("shock").GetBoolean()).IsFalse();
        await Assert.That(permissions.GetProperty("vibrate").GetBoolean()).IsTrue();
        await Assert.That(permissions.GetProperty("live").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task OwnerControl_DisallowedType_IsRejected()
    {
        var user = await CreateUser("permctl");
        var shockerId = await CreateShocker(WebApplicationFactory, user.Id, "Restricted");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        await SetPermissions(client, shockerId, shock: false, live: true);

        var response = await Control(client, shockerId, 50, 1000);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.OK);

        var vibrate = await client.PostAsync("/2/shockers/control", TestHelper.JsonContent(new
        {
            shocks = new[] { new { id = shockerId, type = "Vibrate", intensity = 50, duration = 1000 } }
        }));
        await Assert.That(vibrate.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task SharedShocker_ShowsPermissionsAllowedByBoth()
    {
        var owner = await CreateUser("permshowner");
        var recipient = await CreateUser("permshrecip");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Restricted");

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.UserShares.Add(new UserShare
            {
                SharedWithUserId = recipient.Id,
                ShockerId = shockerId,
                AllowShock = true,
                AllowVibrate = true,
                AllowSound = false,
                AllowLiveControl = true,
                IsPaused = false
            });
            await db.SaveChangesAsync();
        }

        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        await SetPermissions(ownerClient, shockerId, shock: false, live: true);

        using var recipientClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        using var doc = JsonDocument.Parse(await recipientClient.GetStringAsync("/1/shockers/shared"));
        var permissions = doc.RootElement.GetProperty("data")[0].GetProperty("devices")[0].GetProperty("shockers")[0].GetProperty("permissions");
        await Assert.That(permissions.GetProperty("shock").GetBoolean()).IsFalse();
        await Assert.That(permissions.GetProperty("vibrate").GetBoolean()).IsTrue();
        await Assert.That(permissions.GetProperty("sound").GetBoolean()).IsFalse();
        await Assert.That(permissions.GetProperty("live").GetBoolean()).IsTrue();

        var response = await Control(recipientClient, shockerId, 50, 1000);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.OK);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername(prefix), TestHelper.UniqueEmail(prefix), Password);

    private static Task<HttpResponseMessage> SetLimits(HttpClient client, Guid shockerId, int? intensity, int? duration) =>
        SetPermissions(client, shockerId, shock: true, live: true, intensity, duration);

    private static Task<HttpResponseMessage> SetPermissions(HttpClient client, Guid shockerId, bool shock, bool live,
        int? intensity = null, int? duration = null) =>
        client.PutAsync($"/1/shockers/{shockerId}/permissions", TestHelper.JsonContent(new
        {
            permissions = new { shock, vibrate = true, sound = true, live },
            limits = new { intensity, duration }
        }));

    private static Task<HttpResponseMessage> Control(HttpClient client, Guid shockerId, int intensity, int duration) =>
        client.PostAsync("/2/shockers/control", TestHelper.JsonContent(new
        {
            shocks = new[] { new { id = shockerId, type = "Shock", intensity, duration } }
        }));

    private async Task<ShockerControlLog> LastLog(Guid shockerId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.ShockerControlLogs.Where(x => x.ShockerId == shockerId).OrderByDescending(x => x.CreatedAt).FirstAsync();
    }
}
