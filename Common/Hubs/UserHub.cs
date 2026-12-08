using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Authentication;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis;
using OpenShock.Common.Services;
using OpenShock.Common.Services.RedisPubSub;
using Redis.OM;
using Redis.OM.Contracts;

namespace OpenShock.Common.Hubs;

[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.UserSessionApiTokenCombo)]
public sealed class UserHub : Hub<IUserHub>
{
    private readonly ILogger<UserHub> _logger;
    private readonly OpenShockContext _db;
    private readonly IRedisConnectionProvider _provider;
    private readonly IRedisPubService _redisPubService;
    private readonly IControlSender _controlSender;
    /// <summary>
    /// Permissions of the API token this connection authenticated with, or null for a session
    /// connection. Derived per access: SignalR creates a hub instance per invocation, so a field
    /// set in <see cref="OnConnectedAsync"/> would be null everywhere else.
    /// </summary>
    private IReadOnlyList<PermissionType>? TokenPermissions => Context.User?.HasOpenShockApiTokenIdentity() == true
        ? Context.User.GetApiTokenPermissions()
        : null;

    public UserHub(ILogger<UserHub> logger, OpenShockContext db, IRedisConnectionProvider provider,
        IRedisPubService redisPubService, IControlSender controlSender)
    {
        _logger = logger;
        _db = db;
        _provider = provider;
        _redisPubService = redisPubService;
        _controlSender = controlSender;
    }

    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.Welcome(Context.ConnectionId);
        var devicesOnline = _provider.RedisCollection<DeviceOnline>(false);
        var sharedDevices = await _db.Devices
            .Where(x => x.Shockers.Any(y => y.UserShares.Any(z => z.SharedWithUserId == UserId)))
            .Select(x => x.Id.ToString()).ToArrayAsync(Context.ConnectionAborted);

        var own = devicesOnline.Where(x => x.Owner == UserId).ToListAsync();
        var shared = devicesOnline.FindByIdsAsync(sharedDevices);
        await Task.WhenAll(own, shared);

        var final = new List<DeviceOnlineState>();
        final.AddRange(own.Result.Select(x =>
            new DeviceOnlineState
            {
                Device = x.Id,
                Online = true,
                FirmwareVersion = x.FirmwareVersion
            }));
        final.AddRange(shared.Result.Values.Where(x => x is not null).Select(x =>
            new DeviceOnlineState
            {
                Device = x!.Id,
                Online = true,
                FirmwareVersion = x.FirmwareVersion
            }));
        await Clients.Caller.DeviceStatus(final);
    }

    public Task Control(IReadOnlyList<Control> shocks)
    {
        return ControlV2(shocks, null);
    }

    public async Task ControlV2(IReadOnlyList<Control> shocks, string? customName)
    {
        if (!TokenPermissions.IsAllowedAllowOrNull(PermissionType.Shockers_Use)) return;

        var additionalItems = new Dictionary<string, object>();
        var apiTokenId = Context.User?.FindFirst(OpenShockAuthClaims.ApiTokenId);
        if (apiTokenId is not null) additionalItems[OpenShockAuthClaims.ApiTokenId] = apiTokenId.Value;

        var sender = await _db.Users.Where(x => x.Id == UserId).Select(x => new ControlLogSender
        {
            Id = x.Id,
            Name = x.Name,
            Image = x.GetImageUrl(),
            ConnectionId = Context.ConnectionId,
            AdditionalItems = additionalItems,
            CustomName = customName
        }).FirstAsync(Context.ConnectionAborted);

        // Read the token's pause state and limits from the connection's grant. A token connection always has a
        // grant here, because the hub filter checks the connection before every call.
        ApiTokenControlLimits? tokenLimits = null;
        if (TokenPermissions is not null)
        {
            var tokenGrant = HubConnectionAuthority.Get(Context)?.Grant?.Token;
            if (tokenGrant is null) return;

            // A paused token may not control shockers.
            if (tokenGrant.Paused) return;

            tokenLimits = tokenGrant.Limits;
        }

        await _controlSender.ControlByUser(shocks, sender, Clients, tokenLimits, Context.ConnectionAborted);
    }

    public async Task CaptivePortal(Guid deviceId, bool enabled)
    {
        // Require a user session basically
        if (TokenPermissions is not null) return;

        var devices = await _db.Devices.Where(x => x.OwnerId == UserId)
            .AnyAsync(x => x.Id == deviceId, Context.ConnectionAborted);
        if (!devices) return;

        await _redisPubService.SendDeviceCaptivePortal(deviceId, enabled);
    }

    public async Task EmergencyStop(Guid deviceId)
    {
        // Require a user session basically
        if (TokenPermissions is not null) return;

        var devices = await _db.Devices.Where(x => x.OwnerId == UserId)
            .AnyAsync(x => x.Id == deviceId, Context.ConnectionAborted);
        if (!devices) return;

        await _redisPubService.SendDeviceEmergencyStop(deviceId);
    }

    public async Task OtaInstall(Guid deviceId, SemVersion version)
    {
        // Require a user session basically
        if (TokenPermissions is not null) return;

        var devices = await _db.Devices.Where(x => x.OwnerId == UserId)
            .AnyAsync(x => x.Id == deviceId, Context.ConnectionAborted);
        if (!devices) return;

        await _redisPubService.SendDeviceOtaInstall(deviceId, version);
    }

    public async Task Reboot(Guid deviceId)
    {
        // Require a user session basically
        if (TokenPermissions is not null) return;

        var devices = await _db.Devices.Where(x => x.OwnerId == UserId)
            .AnyAsync(x => x.Id == deviceId, Context.ConnectionAborted);
        if (!devices) return;

        await _redisPubService.SendDeviceReboot(deviceId);
    }

    private Guid UserId => _userId ??= Guid.Parse(Context.UserIdentifier!);
    private Guid? _userId;
}
