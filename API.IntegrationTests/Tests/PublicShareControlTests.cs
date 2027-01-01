using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class PublicShareControlTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task SignedInOwnerOnPublicShareIsStillBoundByShareLimits()
    {
        var (owner, shareId, shockerId) = await CreateShareWithShocker("pscowner");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        await EditShareShocker(client, shareId, shockerId, shock: false, vibrate: true, intensity: 15, duration: 500);
        await using var connection = await ConnectAsync(shareId, owner.SessionToken);
        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Vibrate, 60, 2000) });
        var log = (await Logs(shockerId)).Single();
        await Assert.That(log.ControlledByUserId).IsEqualTo((Guid?)owner.Id);
        await Assert.That(log.Intensity).IsEqualTo((byte)15);
        await Assert.That(log.Duration).IsEqualTo(500u);
    }

    [Test]
    public async Task GuestControl_IsClampedToTheTighterOfShareAndShockerLimits()
    {
        var (owner, shareId, shockerId) = await CreateShareWithShocker("pscclamp");
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var shockerLimits = await ownerClient.PutAsync($"/1/shockers/{shockerId}/permissions", TestHelper.JsonContent(new
        {
            permissions = new { shock = true, vibrate = true, sound = true, live = true },
            limits = new { intensity = 30, duration = 5000 }
        }));
        await Assert.That(shockerLimits.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await EditShareShocker(ownerClient, shareId, shockerId, shock: true, vibrate: true, intensity: 60, duration: 1000);

        await using var connection = await ConnectAsync(shareId);
        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Shock, 90, 8000) });

        var log = (await Logs(shockerId)).Single();
        await Assert.That(log.Intensity).IsEqualTo((byte)30);
        await Assert.That(log.Duration).IsEqualTo(1000u);
        await Assert.That(log.ControlledByUserId).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GuestControl_TypeDisallowedByShareOrShocker_IsNotSent(bool disallowedByShare)
    {
        var (owner, shareId, shockerId) = await CreateShareWithShocker("pscperm");
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        if (disallowedByShare)
        {
            await EditShareShocker(ownerClient, shareId, shockerId, shock: false, vibrate: true, intensity: null, duration: null);
        }
        else
        {
            var response = await ownerClient.PutAsync($"/1/shockers/{shockerId}/permissions", TestHelper.JsonContent(new
            {
                permissions = new { shock = false, vibrate = true, sound = true, live = true },
                limits = new { intensity = (int?)null, duration = (int?)null }
            }));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        await using var connection = await ConnectAsync(shareId);
        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Shock, 50, 1000) });
        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Vibrate, 50, 1000) });

        var logs = await Logs(shockerId);
        await Assert.That(logs.Select(x => x.Type).ToArray()).IsEquivalentTo(new[] { ControlType.Vibrate });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GuestControl_PausedShareShockerOrShocker_IsNotSent(bool pauseInShare)
    {
        var (owner, shareId, shockerId) = await CreateShareWithShocker("pscpause");
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        await using var connection = await ConnectAsync(shareId);

        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Vibrate, 50, 1000) });
        await Assert.That((await Logs(shockerId)).Length).IsEqualTo(1);

        var pause = await ownerClient.PostAsync(
            pauseInShare ? $"/1/shares/links/{shareId}/{shockerId}/pause" : $"/1/shockers/{shockerId}/pause",
            TestHelper.JsonContent(new { pause = true }));
        await Assert.That(pause.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await connection.InvokeAsync("Control", new[] { Shock(shockerId, ControlType.Vibrate, 50, 1000) });
        await Assert.That((await Logs(shockerId)).Length).IsEqualTo(1);
    }

    private static Control Shock(Guid shockerId, ControlType type, byte intensity, ushort duration) => new()
    {
        Id = shockerId,
        Type = type,
        Intensity = intensity,
        Duration = duration
    };

    private async Task<(AuthenticatedUser Owner, Guid ShareId, Guid ShockerId)> CreateShareWithShocker(string prefix)
    {
        var owner = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix),
            UniqueNames.Email(prefix), Password);
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Shared");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var created = await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name = "control share" }));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shareId = json.RootElement.GetProperty("data").GetGuid();

        var added = await client.PostAsync($"/1/shares/links/{shareId}/{shockerId}", null);
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.OK);

        return (owner, shareId, shockerId);
    }

    private static async Task EditShareShocker(HttpClient ownerClient, Guid shareId, Guid shockerId, bool shock, bool vibrate,
        int? intensity, int? duration)
    {
        var response = await ownerClient.PatchAsync($"/1/shares/links/{shareId}/{shockerId}", TestHelper.JsonContent(new
        {
            permissions = new { shock, vibrate, sound = true, live = false },
            limits = new { intensity, duration },
            cooldown = (int?)null
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private async Task<ShockerControlLog[]> Logs(Guid shockerId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.ShockerControlLogs.AsNoTracking().Where(x => x.ShockerId == shockerId).ToArrayAsync();
    }

    /// <summary>Connects and waits until the hub admitted the connection (it sends Welcome after its checks).</summary>
    private async Task<HubConnection> ConnectAsync(Guid shareId, string? session = null)
    {
        var server = WebApplicationFactory.Server;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, $"/1/hubs/share/link/{shareId}?name=Guest"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var socket = server.CreateWebSocketClient();
                    if (session is not null)
                        socket.ConfigureRequest = request => request.Headers.Cookie = $"{AuthConstants.UserSessionCookieName}={session}";
                    return await socket.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();

        var welcomed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<JsonElement>("Welcome", _ => welcomed.TrySetResult());
        try
        {
            await connection.StartAsync();
            await welcomed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
