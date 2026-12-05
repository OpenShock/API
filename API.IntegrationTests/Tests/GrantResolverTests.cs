using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Session;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// What an open connection may do, for the connections the gateway holds (live control and hub sockets), which no
/// test reaches end to end. Hub connections are covered through real connections in <see cref="SignalRUserHubTests"/>.
/// </summary>
public sealed class GrantResolverTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Live control: what may be controlled ---

    [Test]
    public async Task LiveControl_Owner_GetsTheirShockersWithTheShockersOwnSettings()
    {
        var owner = await CreateUser("grantowner");
        var (deviceId, shockerId) = await CreateShockerOnDevice(owner.Id);
        await Db(db => db.Shockers.Where(s => s.Id == shockerId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxIntensity, (byte?)40).SetProperty(x => x.AllowSound, false)));

        var grant = await Resolve(LiveControlBySession(owner, deviceId, owner.Id));

        await Assert.That(grant).IsNotNull();
        await Assert.That(grant!.Token).IsNull();
        var shocker = grant.Shockers![shockerId];
        await Assert.That(shocker.Paused).IsFalse();
        await Assert.That(shocker.PermsAndLimits.Intensity).IsEqualTo((byte?)40);
        await Assert.That(shocker.PermsAndLimits.Sound).IsFalse();
        await Assert.That(shocker.PermsAndLimits.Shock).IsTrue();
    }

    [Test]
    public async Task LiveControl_Recipient_GetsTheTighterOfShockerAndShare()
    {
        var owner = await CreateUser("grantshowner");
        var recipient = await CreateUser("grantshrecip");
        var (deviceId, shockerId) = await CreateShockerOnDevice(owner.Id);
        var (_, notSharedShockerId) = await CreateShockerOnDevice(owner.Id, deviceId);
        await Db(db => db.Shockers.Where(s => s.Id == shockerId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxIntensity, (byte?)40).SetProperty(x => x.MaxDuration, (ushort?)null)));
        await Share(shockerId, recipient.Id, share =>
        {
            share.AllowShock = false;
            share.MaxIntensity = 60;
            share.MaxDuration = 2000;
        });

        var grant = await Resolve(LiveControlBySession(recipient, deviceId, owner.Id));

        await Assert.That(grant!.Shockers!.ContainsKey(notSharedShockerId)).IsFalse();
        var shocker = grant.Shockers[shockerId];
        await Assert.That(shocker.PermsAndLimits.Shock).IsFalse();
        await Assert.That(shocker.PermsAndLimits.Vibrate).IsTrue();
        await Assert.That(shocker.PermsAndLimits.Intensity).IsEqualTo((byte?)40);
        await Assert.That(shocker.PermsAndLimits.Duration).IsEqualTo((ushort?)2000);
    }

    [Test]
    public async Task LiveControl_Recipient_PausedByEitherSide()
    {
        var owner = await CreateUser("grantpowner");
        var recipient = await CreateUser("grantprecip");
        var (deviceId, sharePaused) = await CreateShockerOnDevice(owner.Id);
        var (_, shockerPaused) = await CreateShockerOnDevice(owner.Id, deviceId);
        await Share(sharePaused, recipient.Id, share => share.IsPaused = true);
        await Share(shockerPaused, recipient.Id);
        await Db(db => db.Shockers.Where(s => s.Id == shockerPaused).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsPaused, true)));

        var grant = await Resolve(LiveControlBySession(recipient, deviceId, owner.Id));

        await Assert.That(grant!.Shockers![sharePaused].Paused).IsTrue();
        await Assert.That(grant.Shockers[shockerPaused].Paused).IsTrue();
    }

    [Test]
    public async Task LiveControl_RecipientWhoLostEveryShare_StaysConnectedWithNothingToControl()
    {
        var owner = await CreateUser("grantlostowner");
        var recipient = await CreateUser("grantlostrecip");
        var (deviceId, shockerId) = await CreateShockerOnDevice(owner.Id);
        await Share(shockerId, recipient.Id);
        await Db(db => db.UserShares.Where(s => s.ShockerId == shockerId).ExecuteDeleteAsync());

        var grant = await Resolve(LiveControlBySession(recipient, deviceId, owner.Id));

        await Assert.That(grant).IsNotNull();
        await Assert.That(grant!.Shockers!.Count).IsEqualTo(0);
    }

    // --- Live control: whether the connection may go on at all ---

    [Test]
    public async Task LiveControl_Recipient_OwnerDeactivated_MayNotGoOn()
    {
        var owner = await CreateUser("grantdeactowner");
        var recipient = await CreateUser("grantdeactrecip");
        var (deviceId, shockerId) = await CreateShockerOnDevice(owner.Id);
        await Share(shockerId, recipient.Id);
        await Deactivate(owner.Id);

        await Assert.That(await Resolve(LiveControlBySession(recipient, deviceId, owner.Id))).IsNull();
    }

    [Test]
    public async Task LiveControl_Session_Removed_MayNotGoOn()
    {
        var owner = await CreateUser("grantsessgone");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);
        var subject = LiveControlBySession(owner, deviceId, owner.Id);
        await Assert.That(await Resolve(subject)).IsNotNull();

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISessionService>().DeleteSessionsByUserIdAsync(owner.Id);
        }

        await Assert.That(await Resolve(subject)).IsNull();
    }

    [Test]
    public async Task LiveControl_Session_AccountDeactivatedWithTheSessionLeftBehind_MayNotGoOn()
    {
        var owner = await CreateUser("grantsessdeact");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);
        await Deactivate(owner.Id);

        await Assert.That(await Resolve(LiveControlBySession(owner, deviceId, owner.Id))).IsNull();
    }

    [Test]
    public async Task LiveControl_Session_OfAnotherUser_MayNotGoOn()
    {
        var owner = await CreateUser("grantsessmix");
        var other = await CreateUser("grantsessmixother");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);

        var subject = LiveControlBySession(owner, deviceId, owner.Id) with { SessionToken = other.SessionToken };

        await Assert.That(await Resolve(subject)).IsNull();
    }

    [Test]
    public async Task LiveControl_Token_CarriesItsPauseStateAndLimits()
    {
        var owner = await CreateUser("granttok");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);
        var (tokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "grant-live");
        var validUntil = DateTime.UtcNow.AddHours(1);
        await Db(db => db.ApiTokens.Where(t => t.Id == tokenId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.ShockerControlPaused, true)
            .SetProperty(t => t.ShockerControlIntensityMax, (byte)30)
            .SetProperty(t => t.ValidUntil, validUntil)));

        var grant = await Resolve(LiveControlByToken(owner.Id, tokenId, deviceId, owner.Id));

        await Assert.That(grant!.Token!.Paused).IsTrue();
        await Assert.That(grant.Token.Limits.IntensityMax).IsEqualTo((byte)30);
        await Assert.That(grant.ExpiresAt).IsNotNull();
        await Assert.That(grant.IsExpired(validUntil.AddMinutes(1))).IsTrue();
        await Assert.That(grant.IsExpired(validUntil.AddMinutes(-1))).IsFalse();
    }

    public enum TokenChange
    {
        Deleted,
        Expired,
        LostShockersUse,
        OwnerDeactivated
    }

    [Test]
    [Arguments(TokenChange.Deleted)]
    [Arguments(TokenChange.Expired)]
    [Arguments(TokenChange.LostShockersUse)]
    [Arguments(TokenChange.OwnerDeactivated)]
    public async Task LiveControl_Token_ThatMayNoLongerControl_MayNotGoOn(TokenChange change)
    {
        var owner = await CreateUser("granttokgone");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);
        var (tokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "grant-live-gone");
        var subject = LiveControlByToken(owner.Id, tokenId, deviceId, owner.Id);
        await Assert.That(await Resolve(subject)).IsNotNull();

        switch (change)
        {
            case TokenChange.Deleted:
                await Db(db => db.ApiTokens.Where(t => t.Id == tokenId).ExecuteDeleteAsync());
                break;
            case TokenChange.Expired:
                var expired = DateTime.UtcNow.AddMinutes(-1);
                await Db(db => db.ApiTokens.Where(t => t.Id == tokenId).ExecuteUpdateAsync(s => s.SetProperty(t => t.ValidUntil, expired)));
                break;
            case TokenChange.LostShockersUse:
                await Db(async db =>
                {
                    var token = await db.ApiTokens.FirstAsync(t => t.Id == tokenId);
                    token.Permissions = [PermissionType.Shockers_Edit];
                    return await db.SaveChangesAsync();
                });
                break;
            case TokenChange.OwnerDeactivated:
                await Deactivate(owner.Id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }

        await Assert.That(await Resolve(subject)).IsNull();
    }

    [Test]
    public async Task HubConnection_TokenWithoutShockersUse_MayGoOn()
    {
        // Unlike live control, a hub connection serves more than control and checks the permission per call.
        var owner = await CreateUser("grantsignalr");
        var (tokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "grant-hub", [PermissionType.Shockers_Edit]);

        var grant = await Resolve(new ConnectionSubject { Kind = ConnectionKind.SignalR, UserId = owner.Id, ApiTokenId = tokenId });

        await Assert.That(grant).IsNotNull();
        await Assert.That(grant!.Shockers).IsNull();
    }

    [Test]
    public async Task LiveControl_WithoutSessionOrToken_MayNotGoOn()
    {
        var owner = await CreateUser("grantanon");
        var (deviceId, _) = await CreateShockerOnDevice(owner.Id);

        var subject = new ConnectionSubject { Kind = ConnectionKind.LiveControl, UserId = owner.Id, DeviceId = deviceId, DeviceOwnerId = owner.Id };

        await Assert.That(await Resolve(subject)).IsNull();
    }

    // --- The hub's own socket ---

    public enum HubChange
    {
        TokenRegenerated,
        Deleted,
        OwnerDeactivated
    }

    [Test]
    [Arguments(HubChange.TokenRegenerated)]
    [Arguments(HubChange.Deleted)]
    [Arguments(HubChange.OwnerDeactivated)]
    public async Task HubSocket_MayGoOnOnlyWhileTheHubCouldStillConnect(HubChange change)
    {
        var owner = await CreateUser("granthub");
        var (deviceId, hubToken) = await TestHelper.CreateDeviceInDb(WebApplicationFactory, owner.Id);
        var subject = new ConnectionSubject { Kind = ConnectionKind.HubSocket, DeviceId = deviceId, DeviceOwnerId = owner.Id, HubToken = hubToken };
        await Assert.That(await Resolve(subject)).IsNotNull();

        switch (change)
        {
            case HubChange.TokenRegenerated:
                await Db(db => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Token, new string('x', 256))));
                break;
            case HubChange.Deleted:
                await Db(db => db.Devices.Where(d => d.Id == deviceId).ExecuteDeleteAsync());
                break;
            case HubChange.OwnerDeactivated:
                await Deactivate(owner.Id);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, null);
        }

        await Assert.That(await Resolve(subject)).IsNull();
    }

    // --- Helpers ---

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), "SecurePassword123#");

    private static ConnectionSubject LiveControlBySession(AuthenticatedUser user, Guid deviceId, Guid ownerId) => new()
    {
        Kind = ConnectionKind.LiveControl,
        UserId = user.Id,
        SessionToken = user.SessionToken,
        SessionId = SessionIds.FromToken(user.SessionToken),
        DeviceId = deviceId,
        DeviceOwnerId = ownerId
    };

    private static ConnectionSubject LiveControlByToken(Guid userId, Guid tokenId, Guid deviceId, Guid ownerId) => new()
    {
        Kind = ConnectionKind.LiveControl,
        UserId = userId,
        ApiTokenId = tokenId,
        DeviceId = deviceId,
        DeviceOwnerId = ownerId
    };

    private async Task<Grant?> Resolve(ConnectionSubject subject)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGrantResolver>().ResolveAsync(subject, CancellationToken.None);
    }

    private async Task Db(Func<OpenShockContext, Task<int>> action)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<OpenShockContext>());
    }

    /// <summary>A shocker on a new hub of <paramref name="ownerId"/>, or on <paramref name="onDeviceId"/> when given.</summary>
    private async Task<(Guid DeviceId, Guid ShockerId)> CreateShockerOnDevice(Guid ownerId, Guid? onDeviceId = null)
    {
        if (onDeviceId is null)
        {
            var created = await CreateShocker(WebApplicationFactory, ownerId, "Granted");
            await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            return (await db.Shockers.Where(s => s.Id == created).Select(s => s.DeviceId).FirstAsync(), created);
        }

        var shockerId = Guid.CreateVersion7();
        await Db(db =>
        {
            db.Shockers.Add(new Shocker
            {
                Id = shockerId,
                Name = "Granted too",
                Model = ShockerModelType.CaiXianlin,
                RfId = 4321,
                DeviceId = onDeviceId.Value
            });
            return db.SaveChangesAsync();
        });
        return (onDeviceId.Value, shockerId);
    }

    private Task Share(Guid shockerId, Guid recipientId, Action<UserShare>? configure = null) => Db(db =>
    {
        var share = new UserShare
        {
            SharedWithUserId = recipientId,
            ShockerId = shockerId,
            AllowShock = true,
            AllowVibrate = true,
            AllowSound = true,
            AllowLiveControl = true,
            IsPaused = false
        };
        configure?.Invoke(share);
        db.UserShares.Add(share);
        return db.SaveChangesAsync();
    });

    /// <summary>Written straight to the database: no sessions are deleted and nothing is announced.</summary>
    private Task Deactivate(Guid userId) => Db(db =>
    {
        db.UserDeactivations.Add(new UserDeactivation
        {
            DeactivatedUserId = userId,
            DeactivatedByUserId = userId,
            DeleteLater = false
        });
        return db.SaveChangesAsync();
    });
}
