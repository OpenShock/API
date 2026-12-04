using StackExchange.Redis;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.Services.Account;
using OpenShock.Common.Constants;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.PublicShareAccess;
using OpenShock.Common.Services.Session;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class PublicSharePasswordTests
{
    private const string Password = "hunter22";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Loading the share ---

    [Test]
    public async Task ProtectedShare_HidesShockersUntilUnlocked()
    {
        var (_, shareId) = await CreateShareWithShocker("pwhide", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        var locked = await GetShare(visitor, shareId, unlockToken: null);
        await Assert.That(locked.GetProperty("passwordProtected").GetBoolean()).IsTrue();
        await Assert.That(locked.GetProperty("passwordRequired").GetBoolean()).IsTrue();
        await Assert.That(locked.GetProperty("devices").GetArrayLength()).IsEqualTo(0);
        await Assert.That(locked.GetProperty("name").GetString()).IsEqualTo("pw share");

        var token = await Unlock(visitor, shareId, Password);
        var unlocked = await GetShare(visitor, shareId, token);
        await Assert.That(unlocked.GetProperty("passwordRequired").GetBoolean()).IsFalse();
        await Assert.That(unlocked.GetProperty("devices").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task ProtectedShare_BySlug_NeedsTheTokenToo()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwslug", Password, slug: "locked");
        using var visitor = WebApplicationFactory.CreateClient();

        var locked = await GetJson(visitor, $"/1/public/shares/links/by-slug/{owner.Username}/locked", unlockToken: null);
        await Assert.That(locked.GetProperty("passwordRequired").GetBoolean()).IsTrue();

        var token = await Unlock(visitor, shareId, Password);
        var unlocked = await GetJson(visitor, $"/1/public/shares/links/by-slug/{owner.Username}/locked", token);
        await Assert.That(unlocked.GetProperty("devices").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task ProtectedShare_OwnerSeesItWithoutPassword()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwowner", Password);
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var share = await GetShare(ownerClient, shareId, unlockToken: null);
        await Assert.That(share.GetProperty("passwordRequired").GetBoolean()).IsFalse();
        await Assert.That(share.GetProperty("devices").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task ShareWithoutPassword_IsOpen()
    {
        var (_, shareId) = await CreateShareWithShocker("pwnone", password: null);
        using var visitor = WebApplicationFactory.CreateClient();

        var share = await GetShare(visitor, shareId, unlockToken: null);
        await Assert.That(share.GetProperty("passwordProtected").GetBoolean()).IsFalse();
        await Assert.That(share.GetProperty("passwordRequired").GetBoolean()).IsFalse();
        await Assert.That(share.GetProperty("devices").GetArrayLength()).IsEqualTo(1);

        var unlock = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock",
            TestHelper.JsonContent(new { password = Password }));
        await Assert.That(unlock.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task OwnList_ShowsWhetherAShareHasAPassword()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwlist", Password);
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var list = await GetJson(ownerClient, "/1/shares/links", unlockToken: null);
        var entry = list.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == shareId);
        await Assert.That(entry.GetProperty("hasPassword").GetBoolean()).IsTrue();
    }

    // --- Unlocking ---

    [Test]
    public async Task Unlock_WithWrongPassword_Returns401()
    {
        var (_, shareId) = await CreateShareWithShocker("pwwrong", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        var response = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock",
            TestHelper.JsonContent(new { password = "nope-nope" }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Unlock_AfterTooManyWrongPasswords_IsLockedOutEvenWithTheRightOne()
    {
        var (_, shareId) = await CreateShareWithShocker("pwlockout", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        for (var i = 0; i < PublicShareAccessService.MaxFailedAttempts; i++)
        {
            var wrong = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock",
                TestHelper.JsonContent(new { password = "nope-nope" }));
            await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }

        var response = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock",
            TestHelper.JsonContent(new { password = Password }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
    }

    [Test]
    public async Task Unlock_ParallelWrongPasswords_NeverGetPastTheLimit()
    {
        var (_, shareId) = await CreateShareWithShocker("pwparallel", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, PublicShareAccessService.MaxFailedAttempts + 10).Select(_ =>
            visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock", TestHelper.JsonContent(new { password = "nope-nope" }))));

        await Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.Unauthorized)).IsEqualTo(PublicShareAccessService.MaxFailedAttempts);
        await Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests)).IsEqualTo(10);
    }

    [Test]
    public async Task Unlock_WrongPassword_StartsAnExpiringLockoutWindow()
    {
        var (_, shareId) = await CreateShareWithShocker("pwwindow", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock", TestHelper.JsonContent(new { password = "nope-nope" }));

        var redis = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var ttl = await redis.KeyTimeToLiveAsync($"public-share-unlock-failures:{shareId}");
        await Assert.That(ttl).IsNotNull();
        await Assert.That(ttl!.Value).IsLessThanOrEqualTo(PublicShareAccessService.FailedAttemptWindow);
    }

    [Test]
    public async Task Unlock_CorrectPasswords_DoNotCountTowardsTheLockout()
    {
        var (_, shareId) = await CreateShareWithShocker("pwnocount", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        for (var i = 0; i <= PublicShareAccessService.MaxFailedAttempts; i++)
        {
            var response = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock", TestHelper.JsonContent(new { password = Password }));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task Unlock_WhitespacePassword_CanBeEntered()
    {
        const string spaces = "     ";
        var (_, shareId) = await CreateShareWithShocker("pwspaces", spaces);
        using var visitor = WebApplicationFactory.CreateClient();

        var token = await Unlock(visitor, shareId, spaces);
        await Assert.That(token).IsNotEmpty();
    }

    [Test]
    public async Task Lockout_RejectedAttempts_AreNotCounted()
    {
        var access = WebApplicationFactory.Services.GetRequiredService<IPublicShareAccessService>();
        var shareId = Guid.NewGuid();

        for (var i = 0; i < PublicShareAccessService.MaxFailedAttempts - 1; i++)
            await Assert.That(await access.TryReserveAttemptAsync(shareId)).IsNotNull();

        // The last attempt is a correct password still being checked when another one is rejected.
        var inFlight = await access.TryReserveAttemptAsync(shareId);
        await Assert.That(inFlight).IsNotNull();
        await Assert.That(await access.TryReserveAttemptAsync(shareId)).IsNull();
        await access.ReleaseAttemptAsync(shareId, inFlight!);

        await Assert.That(await access.TryReserveAttemptAsync(shareId)).IsNotNull();
    }

    [Test]
    public async Task Lockout_ReleaseFromAnEndedWindow_DoesNotCountAgainstTheNextOne()
    {
        var access = WebApplicationFactory.Services.GetRequiredService<IPublicShareAccessService>();
        var redis = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var shareId = Guid.NewGuid();

        var stale = await access.TryReserveAttemptAsync(shareId);
        await redis.KeyDeleteAsync($"public-share-unlock-failures:{shareId}");

        for (var i = 0; i < PublicShareAccessService.MaxFailedAttempts; i++)
            await Assert.That(await access.TryReserveAttemptAsync(shareId)).IsNotNull();

        await access.ReleaseAttemptAsync(shareId, stale!);
        await Assert.That(await access.TryReserveAttemptAsync(shareId)).IsNull();
    }

    [Test]
    public async Task Lockout_CorrectPassword_DoesNotStartTheWindow()
    {
        var access = WebApplicationFactory.Services.GetRequiredService<IPublicShareAccessService>();
        var redis = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var shareId = Guid.NewGuid();
        var key = $"public-share-unlock-failures:{shareId}";

        var correct = await access.TryReserveAttemptAsync(shareId);
        await access.ReleaseAttemptAsync(shareId, correct!);
        await Assert.That(await redis.KeyExistsAsync(key)).IsFalse();

        // The first incorrect password starts a full window.
        await access.TryReserveAttemptAsync(shareId);
        var ttl = await redis.KeyTimeToLiveAsync(key);
        await Assert.That(ttl).IsNotNull();
        await Assert.That(ttl!.Value).IsGreaterThan(PublicShareAccessService.FailedAttemptWindow - TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task Unlock_TokenIsOnlyValidForItsShare()
    {
        var (_, shareId) = await CreateShareWithShocker("pwscope", Password);
        var (_, otherShareId) = await CreateShareWithShocker("pwscopeo", Password);
        using var visitor = WebApplicationFactory.CreateClient();

        var token = await Unlock(visitor, shareId, Password);
        var other = await GetShare(visitor, otherShareId, token);
        await Assert.That(other.GetProperty("passwordRequired").GetBoolean()).IsTrue();
    }

    // --- Changing the password ---

    [Test]
    public async Task ChangingThePassword_InvalidatesEarlierTokens()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwchange", Password);
        using var visitor = WebApplicationFactory.CreateClient();
        var token = await Unlock(visitor, shareId, Password);

        await SetPassword(owner, shareId, "another-one");

        var share = await GetShare(visitor, shareId, token);
        await Assert.That(share.GetProperty("passwordRequired").GetBoolean()).IsTrue();

        var wrongOld = await visitor.PostAsync($"/1/public/shares/links/{shareId}/unlock",
            TestHelper.JsonContent(new { password = Password }));
        await Assert.That(wrongOld.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Unlock(visitor, shareId, "another-one");
    }

    [Test]
    public async Task RemovingThePassword_OpensTheShare()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwremove", Password);

        var updated = await SetPassword(owner, shareId, null);
        await Assert.That(updated.GetProperty("hasPassword").GetBoolean()).IsFalse();

        using var visitor = WebApplicationFactory.CreateClient();
        var share = await GetShare(visitor, shareId, unlockToken: null);
        await Assert.That(share.GetProperty("passwordRequired").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task SettingAPassword_ThatIsTooShort_Returns400()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwshort", password: null);
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);

        var response = await ownerClient.PutAsync($"/1/shares/links/{shareId}/password",
            TestHelper.JsonContent(new { password = "abc" }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task SettingThePassword_OfSomeoneElsesShare_Returns404()
    {
        var (_, shareId) = await CreateShareWithShocker("pwforeign", password: null);
        var other = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("pwforeigno"),
            TestHelper.UniqueEmail("pwforeigno"), "SecurePassword123#");
        using var otherClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);

        var response = await otherClient.PutAsync($"/1/shares/links/{shareId}/password",
            TestHelper.JsonContent(new { password = Password }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Profile_DefaultShare_SaysWhetherItIsPasswordProtected()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwprofile", Password);
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var profile = await ownerClient.PutAsync("/1/account/profile",
            TestHelper.JsonContent(new
                { isPublic = true, socials = Array.Empty<object>(), defaultPublicShareId = shareId }));
        await Assert.That(profile.IsSuccessStatusCode).IsTrue();

        using var visitor = WebApplicationFactory.CreateClient();
        var json = await GetJson(visitor, $"/1/public/users/{owner.Username}", unlockToken: null, unwrapData: false);
        await Assert.That(json.GetProperty("defaultPublicShare").GetProperty("passwordProtected").GetBoolean())
            .IsTrue();
    }

    // --- The hub ---

    [Test]
    public async Task Hub_WithoutToken_IsRejected()
    {
        var (_, shareId) = await CreateShareWithShocker("pwhubnone", Password);

        await AssertCannotConnectAsync(shareId, unlockToken: null);
        await AssertCannotConnectAsync(shareId, unlockToken: "not-a-real-token-not-a-real-tok");

        // The same route admits a valid token, so the rejections above came from the password check.
        using var visitor = WebApplicationFactory.CreateClient();
        await using var connection = await ConnectAsync(shareId, await Unlock(visitor, shareId, Password));
        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task Hub_WithToken_ConnectsAndCanCall()
    {
        var (_, shareId) = await CreateShareWithShocker("pwhubok", Password);
        using var visitor = WebApplicationFactory.CreateClient();
        var token = await Unlock(visitor, shareId, Password);

        await using var connection = await ConnectAsync(shareId, token);
        await connection.InvokeAsync("Control", Array.Empty<Control>());
        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task Hub_OwnerConnectsWithoutToken()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubowner", Password);

        await using var connection = await ConnectAsync(shareId, unlockToken: null, sessionToken: owner.SessionToken);
        await connection.InvokeAsync("Control", Array.Empty<Control>());
        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task Hub_ChangingThePassword_ClosesOpenConnections()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubchange", Password);
        using var visitor = WebApplicationFactory.CreateClient();
        var token = await Unlock(visitor, shareId, Password);
        await using var connection = await ConnectAsync(shareId, token);

        await SetPassword(owner, shareId, "another-one");

        await AssertConnectionClosesAsync(connection);
        await AssertCannotConnectAsync(shareId, token);
    }

    [Test]
    public async Task Hub_SettingAPassword_ClosesGuestsWhoGotInWithout()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubset", password: null);
        await using var connection = await ConnectAsync(shareId, unlockToken: null);

        await SetPassword(owner, shareId, Password);

        await AssertConnectionClosesAsync(connection);
    }

    [Test]
    public async Task Hub_RemovingThePassword_KeepsConnectionsOpen()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubremove", Password);
        using var visitor = WebApplicationFactory.CreateClient();
        var token = await Unlock(visitor, shareId, Password);
        await using var connection = await ConnectAsync(shareId, token);

        await SetPassword(owner, shareId, null);

        await Task.Delay(WebApplicationFactory.HubRevalidationInterval + TimeSpan.FromMilliseconds(500));
        await connection.InvokeAsync("Control", Array.Empty<Control>());
        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }

    [Test]
    public async Task Hub_DeletingTheShare_ClosesOpenConnections()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubdelete", password: null);
        await using var connection = await ConnectAsync(shareId, unlockToken: null);

        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var response = await ownerClient.DeleteAsync($"/1/shares/links/{shareId}");
        await Assert.That(response.IsSuccessStatusCode).IsTrue();

        await AssertConnectionClosesAsync(connection);
    }

    [Test]
    public async Task Hub_PasswordChangedWithoutAnnouncement_ClosesOnTheNextCheck()
    {
        var (_, shareId) = await CreateShareWithShocker("pwhubfallback", Password);
        using var visitor = WebApplicationFactory.CreateClient();
        var token = await Unlock(visitor, shareId, Password);
        await using var connection = await ConnectAsync(shareId, token);
        // Checked once here, so the call below has to be a re-check.
        await connection.InvokeAsync("Control", Array.Empty<Control>());

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var stamp = Guid.CreateVersion7();
            await db.PublicShares.Where(x => x.Id == shareId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PasswordStamp, stamp));
        }

        await Task.Delay(WebApplicationFactory.HubRevalidationInterval + TimeSpan.FromMilliseconds(500));
        Exception? failure = null;
        try
        {
            await connection.InvokeAsync("Control", Array.Empty<Control>());
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await Assert.That(failure).IsNotNull();
        await AssertConnectionClosesAsync(connection);
    }

    [Test]
    public async Task Hub_LoggedInVisitor_IsClosedOnLogout()
    {
        var (_, shareId) = await CreateShareWithShocker("pwhublogout", password: null);
        var visitor = await TestHelper.CreateAndLoginUser(WebApplicationFactory,
            TestHelper.UniqueUsername("pwhublogoutv"), TestHelper.UniqueEmail("pwhublogoutv"), "SecurePassword123#");
        await using var connection = await ConnectAsync(shareId, unlockToken: null, sessionToken: visitor.SessionToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISessionService>()
                .DeleteSessionByTokenAsync(visitor.SessionToken);
        }

        await AssertConnectionClosesAsync(connection);
    }

    [Test]
    public async Task Hub_DeactivatingTheOwner_ClosesGuestsAndLoggedInVisitors()
    {
        var (owner, shareId) = await CreateShareWithShocker("pwhubownerdeact", password: null);
        var visitor = await TestHelper.CreateAndLoginUser(WebApplicationFactory,
            TestHelper.UniqueUsername("pwhubownerdeactv"), TestHelper.UniqueEmail("pwhubownerdeactv"), "SecurePassword123#");
        await using var guestConnection = await ConnectAsync(shareId, unlockToken: null);
        await using var visitorConnection = await ConnectAsync(shareId, unlockToken: null, sessionToken: visitor.SessionToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAccountService>()
                .DeactivateAccountAsync(owner.Id, owner.Id, deleteLater: false);
        }

        await AssertConnectionClosesAsync(guestConnection);
        await AssertConnectionClosesAsync(visitorConnection);
    }

    // --- Helpers ---

    private async Task<(AuthenticatedUser Owner, Guid ShareId)> CreateShareWithShocker(string prefix,
        string? password, string? slug = null)
    {
        var owner = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername(prefix),
            TestHelper.UniqueEmail(prefix), "SecurePassword123#");
        var (deviceId, _) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id, "pw hub");

        var shockerId = Guid.CreateVersion7();
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.Shockers.Add(new Shocker
            {
                Id = shockerId, Name = "pw shocker", RfId = 1234, DeviceId = deviceId,
                Model = ShockerModelType.CaiXianlin
            });
            await db.SaveChangesAsync();
        }

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var created = await client.PostAsync("/1/shares/links",
            TestHelper.JsonContent(new { name = "pw share", password, slug }));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var shareId = json.RootElement.GetProperty("data").GetGuid();

        var added = await client.PostAsync($"/1/shares/links/{shareId}/{shockerId}", null);
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.OK);

        return (owner, shareId);
    }

    private Task<JsonElement> GetShare(HttpClient client, Guid shareId, string? unlockToken)
        => GetJson(client, $"/1/public/shares/links/{shareId}", unlockToken);

    private static async Task<JsonElement> GetJson(HttpClient client, string path, string? unlockToken,
        bool unwrapData = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (unlockToken is not null) request.Headers.Add(AuthConstants.PublicShareUnlockHeaderName, unlockToken);

        var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = unwrapData ? json.RootElement.GetProperty("data") : json.RootElement;
        return root.Clone();
    }

    private static async Task<string> Unlock(HttpClient client, Guid shareId, string password)
    {
        var response = await client.PostAsync($"/1/public/shares/links/{shareId}/unlock",
            TestHelper.JsonContent(new { password }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<JsonElement> SetPassword(AuthenticatedUser owner, Guid shareId, string? password)
    {
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var response = await client.PutAsync($"/1/shares/links/{shareId}/password",
            TestHelper.JsonContent(new { password }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    /// <summary>Connects and waits until the hub admitted the connection (it sends Welcome after its checks).</summary>
    private async Task<HubConnection> ConnectAsync(Guid shareId, string? unlockToken, string? sessionToken = null)
    {
        var (connection, welcomed) = BuildConnection(shareId, unlockToken, sessionToken);
        try
        {
            await connection.StartAsync();
            await welcomed.WaitAsync(TimeSpan.FromSeconds(30));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private (HubConnection Connection, Task Welcomed) BuildConnection(Guid shareId, string? unlockToken, string? sessionToken = null)
    {
        var server = WebApplicationFactory.Server;
        var path = $"/1/hubs/share/link/{shareId}?name=Guest";
        if (unlockToken is not null) path += $"&unlockToken={Uri.EscapeDataString(unlockToken)}";

        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, path), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.CreateWebSocketClient();
                    if (sessionToken is not null)
                        client.ConfigureRequest = request =>
                            request.Headers.Cookie = $"{AuthConstants.UserSessionCookieName}={sessionToken}";
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();

        var welcomed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<JsonElement>("Welcome", _ => welcomed.TrySetResult());
        return (connection, welcomed.Task);
    }

    /// <summary>
    /// The handshake succeeds, then the hub rejects the connection in its admission checks: it closes without
    /// being welcomed. Any other failure, such as a broken route, fails the test.
    /// </summary>
    private async Task AssertCannotConnectAsync(Guid shareId, string? unlockToken)
    {
        var (connection, welcomed) = BuildConnection(shareId, unlockToken);
        await using (connection)
        {
            await connection.StartAsync();
            await AssertConnectionClosesAsync(connection);
            await Assert.That(welcomed.IsCompleted).IsFalse();
        }
    }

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
