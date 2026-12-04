using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.Models.Response;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis;
using OpenShock.Common.Services.Geo;
using OpenShock.IntegrationTests.Shared;
using Redis.OM.Contracts;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Which gateway <c>/2/device/assignLCG</c> hands a hub. Where loads are given, they are chosen so that the
/// wrong pick would win on load alone: the provisioner picks randomly among equally loaded nodes, so equal loads
/// would let a broken rule pass half the time.
/// </summary>
public sealed class LcgAssignmentTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // Every test here wipes the whole Redis node collection
    private const string GatewayAssignment = "gateway_assignment";

    private static readonly GeoPoint Seattle = new(47.61, -122.33);
    private static readonly GeoPoint NewYork = new(40.71, -74.01);
    private static readonly GeoPoint Oregon = new(45.60, -121.18);
    private static readonly GeoPoint Virginia = new(39.04, -77.49);
    private static readonly GeoPoint Frankfurt = new(50.11, 8.68);
    private static readonly GeoPoint Munich = new(48.14, 11.58);
    private static readonly GeoPoint Hamburg = new(53.55, 9.99);
    private static readonly GeoPoint Vienna = new(48.21, 16.37);

    private Guid _userId;
    private string _hubToken = string.Empty;

    [Before(Test)]
    public async Task Setup()
    {
        _userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("lcg"), UniqueNames.Email("lcg"), "SecurePassword123#");
        (_, _hubToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, _userId);
    }

    [After(Test)]
    public async Task Teardown()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var lcgNodes = scope.ServiceProvider.GetRequiredService<IRedisConnectionProvider>().RedisCollection<LcgNode>(false);

        await db.Devices.Where(x => x.OwnerId == _userId).ExecuteDeleteAsync();
        await db.Users.Where(x => x.Id == _userId).ExecuteDeleteAsync();

        await lcgNodes.DeleteAsync(await lcgNodes.ToListAsync());
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task PicksGatewayInNearestCountry_WhenRequesterCountryHasNone()
    {
        await AddGateway("us1.example.com", "US", null);
        await AddGateway("de1.example.com", "DE", null);
        await AddGateway("jp1.example.com", "JP", null);

        await Assert.That(await AssignHost("AT")).IsEqualTo("de1.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    [Arguments("US")]
    [Arguments("XX")] // Cloudflare's "unknown", which takes the no-country path
    public async Task NoGateways_Returns503(string requesterCountry)
    {
        using var response = await SendAssignRequest(requesterCountry);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    [Arguments("XX")]
    [Arguments("DE")]
    public async Task GatewaysOfAnotherEnvironment_AreNotAssigned(string requesterCountry)
    {
        await AddGateway("de-dev.example.com", "DE", null, environment: "SomethingThatDoesntExist!");

        using var response = await SendAssignRequest(requesterCountry);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    [Arguments(8080, "/gateway", 2u, "/gateway/2/ws/hub")]
    [Arguments(443, "", 2u, "/2/ws/hub")]
    [Arguments(443, "", 1u, "/1/ws/hub")]
    public async Task AdvertisesGatewayPortAndPath(int port, string pathPrefix, uint schemaVersion, string expectedPath)
    {
        await AddGateway("de1.example.com", "DE", null, port: (ushort)port, pathPrefix: pathPrefix);

        using var response = await SendAssignRequest("DE", schemaVersion);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var data = await response.Content.ReadFromJsonAsync<LcgNodeResponseV2>();
        await Assert.That(data).IsNotNull();
        await Assert.That(data!.Host).IsEqualTo("de1.example.com");
        await Assert.That(data.Port).IsEqualTo((ushort)port);
        await Assert.That(data.Path).IsEqualTo(expectedPath);
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    [Arguments(47.61, -122.33, 50, 0, "us-west.example.com")] // Seattle
    [Arguments(40.71, -74.01, 0, 50, "us-east.example.com")] // New York
    public async Task PicksClosestGatewayWithinSameCountry_OverLoad(double latitude, double longitude, int westLoad, int eastLoad, string expectedHost)
    {
        // Both gateways are "US", so the country table alone ties them; coordinates break the tie, even against load
        await AddGateway("us-west.example.com", "US", Oregon, load: (byte)westLoad);
        await AddGateway("us-east.example.com", "US", Virginia, load: (byte)eastLoad);

        await Assert.That(await AssignHost("US", new GeoPoint(latitude, longitude))).IsEqualTo(expectedHost);
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task UsesCoordinatesWithoutCountryHeader()
    {
        await AddGateway("us-west.example.com", "US", Oregon, load: 50);
        await AddGateway("de1.example.com", "DE", Frankfurt, load: 0);

        await Assert.That(await AssignHost(null, Seattle)).IsEqualTo("us-west.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task FallsBackToCountryWhenClientHasNoLocation()
    {
        await AddGateway("us-west.example.com", "US", Oregon, load: 0);
        await AddGateway("de1.example.com", "DE", Frankfurt, load: 50);

        await Assert.That(await AssignHost("DE")).IsEqualTo("de1.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task FallsBackToCountryForGatewayWithoutLocation()
    {
        // A gateway that has not configured coordinates must still be assignable by country.
        await AddGateway("us-west.example.com", "US", Oregon, load: 0);
        await AddGateway("de1.example.com", "DE", null, load: 50);

        await Assert.That(await AssignHost("DE", Frankfurt)).IsEqualTo("de1.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task MixedCoordinatesLeaveRegionUntouched()
    {
        // us-east has no coordinates, so the US region can't be ranked fairly and must fall back to
        // pure load balancing, rather than us-east winning on a 0 km same-country score.
        await AddGateway("us-west.example.com", "US", Oregon, load: 0);
        await AddGateway("us-east.example.com", "US", null, load: 50);

        await Assert.That(await AssignHost("US", NewYork)).IsEqualTo("us-west.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    [Arguments(null)]
    [Arguments("XX")]
    public async Task LeastLoadedWinsWithoutGeoInformation(string? requesterCountry)
    {
        await AddGateway("us-west.example.com", "US", Oregon, load: 80);
        await AddGateway("de1.example.com", "DE", Frankfurt, load: 20);

        await Assert.That(await AssignHost(requesterCountry)).IsEqualTo("de1.example.com");
    }

    [Test]
    [NotInParallel(GatewayAssignment)]
    public async Task CoordinatesDoNotCrossCountryPick()
    {
        // Munich is nearer Vienna than Hamburg, but coordinates only refine the country pick.
        await AddGateway("de1.example.com", "DE", Hamburg);
        await AddGateway("at1.example.com", "AT", Vienna);

        await Assert.That(await AssignHost("DE", Munich)).IsEqualTo("de1.example.com");
    }

    private async Task AddGateway(string host, string country, GeoPoint? location, byte load = 0,
        ushort port = 443, string pathPrefix = "", string? environment = null)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var lcgNodes = scope.ServiceProvider.GetRequiredService<IRedisConnectionProvider>().RedisCollection<LcgNode>(false);

        var id = host;
        if (port != 443) id += ":" + port;
        id += pathPrefix;

        await lcgNodes.InsertAsync(new LcgNode
        {
            Id = id,
            Host = host,
            Port = port,
            PathPrefix = pathPrefix,
            Country = country,
            Latitude = location?.Latitude,
            Longitude = location?.Longitude,
            Load = load,
            Environment = environment ?? scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>().EnvironmentName
        });
    }

    private async Task<HttpResponseMessage> SendAssignRequest(string? requesterCountry, uint schemaVersion = 2, GeoPoint? clientLocation = null)
    {
        var request = HeaderIpEnrichmentService.Place(
            new HttpRequestMessage(HttpMethod.Get, $"/2/device/assignLCG?version={schemaVersion}"), location: clientLocation);
        if (!string.IsNullOrEmpty(requesterCountry)) request.Headers.Add("CF-IPCountry", requesterCountry);

        using var client = TestHelper.CreateHubTokenClient(WebApplicationFactory, _hubToken);
        return await client.SendAsync(request);
    }

    private async Task<string> AssignHost(string? requesterCountry, GeoPoint? clientLocation = null)
    {
        using var response = await SendAssignRequest(requesterCountry, clientLocation: clientLocation);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var data = await response.Content.ReadFromJsonAsync<LcgNodeResponseV2>();
        await Assert.That(data).IsNotNull();
        return data!.Host;
    }
}
