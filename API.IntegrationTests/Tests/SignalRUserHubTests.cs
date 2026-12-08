using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.Services.Account;
using OpenShock.Common.Constants;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis;
using OpenShock.IntegrationTests.Shared;
using StackExchange.Redis;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class SignalRUserHubTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    /// <summary>
    /// A host that runs the periodic connection check every second, for the tests of that check. Those tests open
    /// their connection against this host. Everything else can use either host, because they share the database and Redis.
    /// </summary>
    [ClassDataSource<FrequentConnectionCheckWebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required FrequentConnectionCheckWebApplicationFactory FrequentChecks { get; init; }

    // --- Negotiate: credentials the user hub does not accept ---

    [Test]
    public async Task Negotiate_WithoutAuth_Returns401()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.PostAsync("/1/hubs/user/negotiate?negotiateVersion=1", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Negotiate_WithHubToken_Returns401()
    {
        // Hub/device tokens should NOT work on user hub
        var user = await CreateUser("hubneghub");
        var (_, hubToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, user.Id, "NegTestDevice");
        using var client = TestHelper.CreateHubTokenClient(WebApplicationFactory, hubToken);

        var response = await client.PostAsync("/1/hubs/user/negotiate?negotiateVersion=1", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // --- A revocation closes the open connections it concerns right away, without them calling anything ---

    [Test]
    public async Task Logout_ClosesTheSessionsOpenConnection()
    {
        var user = await CreateUser("hubkicklogout");
        var other = await CreateUser("hubkickother");
        await using var connection = await ConnectAsync("Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");
        await using var otherConnection = await ConnectAsync("Cookie", $"{AuthConstants.UserSessionCookieName}={other.SessionToken}");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var logout = await client.PostAsync("/1/account/logout", null);
        await Assert.That(logout.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await AssertConnectionClosesAsync(connection);

        // Nobody else is affected.
        await otherConnection.InvokeAsync("Reboot", Guid.CreateVersion7());
        await Assert.That(otherConnection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task DeletingAnApiToken_ClosesItsOpenConnection()
    {
        var user = await CreateUser("hubkicktoken");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-kick-deleted");
        var (_, otherRawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-kick-kept");
        await using var connection = await ConnectAsync(AuthConstants.ApiTokenHeaderName, rawToken);
        await using var otherConnection = await ConnectAsync(AuthConstants.ApiTokenHeaderName, otherRawToken);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.DeleteAsync($"/1/tokens/{tokenId}");
        await Assert.That(response.IsSuccessStatusCode).IsTrue();

        await AssertConnectionClosesAsync(connection);

        await otherConnection.InvokeAsync("Reboot", Guid.CreateVersion7());
        await Assert.That(otherConnection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task DeactivatingAnAccount_ClosesItsSessionAndApiTokenConnections()
    {
        var user = await CreateUser("hubkickdeact");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-kick-deactivated");
        await using var sessionConnection = await ConnectAsync("Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");
        await using var tokenConnection = await ConnectAsync(AuthConstants.ApiTokenHeaderName, rawToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var accountService = scope.ServiceProvider.GetRequiredService<IAccountService>();
            await accountService.DeactivateAccountAsync(user.Id, user.Id, deleteLater: false);
        }

        await AssertConnectionClosesAsync(sessionConnection);
        await AssertConnectionClosesAsync(tokenConnection);
    }

    [Test]
    public async Task SessionExpiring_ClosesItsOpenConnection()
    {
        var user = await CreateUser("hubkickexpire");
        await using var connection = await ConnectAsync("Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");

        // Let the session reach the end of its lifetime in Redis, as an unused one does.
        var redis = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await Assert.That(await redis.KeyExpireAsync(SessionKey(user.SessionToken), TimeSpan.FromMilliseconds(100))).IsTrue();

        await AssertConnectionClosesAsync(connection);
    }

    [Test]
    public async Task DeletingAnAccount_ClosesItsSessionAndApiTokenConnections()
    {
        var admin = await CreateUser("hubkickadmin");
        var user = await CreateUser("hubkickdelete");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-kick-deleted-account");
        await using var sessionConnection = await ConnectAsync("Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");
        await using var tokenConnection = await ConnectAsync(AuthConstants.ApiTokenHeaderName, rawToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var adminUser = await db.Users.FirstAsync(u => u.Id == admin.Id);
            adminUser.Roles = [RoleType.Admin];
            await db.SaveChangesAsync();

            await scope.ServiceProvider.GetRequiredService<IAccountService>().DeleteAccountAsync(admin.Id, user.Id);
            await Assert.That(await db.Users.AnyAsync(u => u.Id == user.Id)).IsFalse();
        }

        await AssertConnectionClosesAsync(sessionConnection);
        await AssertConnectionClosesAsync(tokenConnection);
    }

    [Test]
    public async Task PausingAnApiToken_ClosesItsConnection()
    {
        var user = await CreateUser("hubtokenedit");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-token-edited");
        await using var connection = await ConnectAsync(AuthConstants.ApiTokenHeaderName, rawToken);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var paused = await client.PatchAsync($"/2/tokens/{tokenId}/paused", TestHelper.JsonContent(new { paused = true }));
        await Assert.That(paused.IsSuccessStatusCode).IsTrue();

        await AssertConnectionClosesAsync(connection);
    }

    // --- Public share guests hold nothing that can be revoked and are not affected by the checks ---

    [Test]
    public async Task PublicShareHub_Guest_CanConnectAndKeepCalling()
    {
        var owner = await CreateUser("hubguestowner");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var created = await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name = "guest hub" }));
        await Assert.That(created.IsSuccessStatusCode).IsTrue();
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shareId = json.RootElement.GetProperty("data").GetGuid();

        await using var connection = await ConnectAsync(FrequentChecks, null, null, $"/1/hubs/share/link/{shareId}?name=Guest");

        await connection.InvokeAsync("Control", Array.Empty<Control>());
        await Task.Delay(FrequentChecks.ConnectionCheckInterval + TimeSpan.FromMilliseconds(500));
        await connection.InvokeAsync("Control", Array.Empty<Control>());

        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }

    // --- Backstop: a revocation that was never announced is found by the periodic check, also on an idle connection ---

    [Test]
    public async Task Idle_AfterSessionRemovedWithoutAnnouncement_ClosesConnection()
    {
        var user = await CreateUser("hubrevalsess");
        await using var connection = await ConnectCheckedSessionAsync(FrequentChecks, user);

        // Removed straight from Redis: no revocation message, and a deleted key raises no expiry event.
        var redis = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await Assert.That(await redis.KeyDeleteAsync(SessionKey(user.SessionToken))).IsTrue();

        await AssertIdleConnectionClosesAsync(connection);
    }

    [Test]
    public async Task Idle_AfterAccountDeactivated_WithTheSessionLeftBehind_ClosesConnection()
    {
        // Deactivation removes sessions after its database commit; if that step fails the session survives.
        var user = await CreateUser("hubrevaldeact");
        await using var connection = await ConnectCheckedSessionAsync(FrequentChecks, user);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.UserDeactivations.Add(new UserDeactivation
            {
                DeactivatedUserId = user.Id,
                DeactivatedByUserId = user.Id,
                DeleteLater = false
            });
            await db.SaveChangesAsync();
        }

        await AssertIdleConnectionClosesAsync(connection);
    }

    public enum UnannouncedTokenChange
    {
        Deleted,
        Paused,
        Expired,
        OwnerDeactivated
    }

    [Test]
    [Arguments(UnannouncedTokenChange.Deleted)]
    [Arguments(UnannouncedTokenChange.Paused)]
    [Arguments(UnannouncedTokenChange.Expired)]
    [Arguments(UnannouncedTokenChange.OwnerDeactivated)]
    public async Task Idle_AfterApiTokenChangedWithoutAnnouncement_ClosesConnection(UnannouncedTokenChange change)
    {
        var user = await CreateUser("hubrevaltok");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-revalidate");
        await using var connection = await ConnectAsync(FrequentChecks, AuthConstants.ApiTokenHeaderName, rawToken);
        await connection.InvokeAsync("Reboot", Guid.CreateVersion7());

        // Written straight to the database, so no revocation message is published.
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var tokens = db.ApiTokens.Where(t => t.Id == tokenId);
            switch (change)
            {
                case UnannouncedTokenChange.Deleted:
                    await tokens.ExecuteDeleteAsync();
                    break;
                case UnannouncedTokenChange.Paused:
                    await tokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.ShockerControlPaused, true));
                    break;
                case UnannouncedTokenChange.Expired:
                    var expired = DateTime.UtcNow.AddMinutes(-1);
                    await tokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.ValidUntil, expired));
                    break;
                case UnannouncedTokenChange.OwnerDeactivated:
                    db.UserDeactivations.Add(new UserDeactivation
                    {
                        DeactivatedUserId = user.Id,
                        DeactivatedByUserId = user.Id,
                        DeleteLater = false
                    });
                    await db.SaveChangesAsync();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change), change, null);
            }
        }

        await AssertIdleConnectionClosesAsync(connection);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), "SecurePassword123#");

    /// <summary>Opens a session connection and makes one call on it, so it has been checked once.</summary>
    private static async Task<HubConnection> ConnectCheckedSessionAsync(WebApplicationFactory factory, AuthenticatedUser user)
    {
        var connection = await ConnectAsync(factory, "Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");
        await connection.InvokeAsync("Reboot", Guid.CreateVersion7());
        return connection;
    }

    /// <summary>The Redis key a session is stored under.</summary>
    private static string SessionKey(string sessionToken) =>
        $"{typeof(LoginSession).FullName}:{SessionIds.FromToken(sessionToken)}";

    /// <summary>
    /// Opens a real hub connection against the in-process test server. The hub only allows WebSockets, which
    /// the test server offers through its own client rather than through an HttpMessageHandler.
    /// </summary>
    private Task<HubConnection> ConnectAsync(string? headerName, string? headerValue, string path = "/1/hubs/user")
        => ConnectAsync(WebApplicationFactory, headerName, headerValue, path);

    internal static async Task<HubConnection> ConnectAsync(WebApplicationFactory factory, string? headerName, string? headerValue, string path = "/1/hubs/user")
    {
        var server = factory.Server;

        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, path), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    if (headerName is not null) client.ConfigureRequest = request => request.Headers[headerName] = headerValue;
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();

        await connection.StartAsync();
        return connection;
    }

    /// <summary>
    /// Asserts that the server closes a connection that makes no calls. With no call and no announcement, only the
    /// periodic check can find the change. Also asserts that a call afterwards fails.
    /// </summary>
    private static async Task AssertIdleConnectionClosesAsync(HubConnection connection)
    {
        await AssertConnectionClosesAsync(connection);

        await Assert.That(async () => await connection.InvokeAsync("Reboot", Guid.CreateVersion7())).ThrowsException();
    }

    /// <summary>
    /// Waits for the server to close the connection, without making a call on it. On the default host the periodic
    /// check is too slow to do that within the wait (see <see cref="WebApplicationFactory.ConnectionCheckInterval"/>),
    /// so the close must come from an announced change or a session expiry event.
    /// </summary>
    private static async Task AssertConnectionClosesAsync(HubConnection connection)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (connection.State != HubConnectionState.Disconnected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Disconnected);
    }
}
