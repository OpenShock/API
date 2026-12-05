using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net;
using MessagePack;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis;
using OpenShock.Common.Redis.PubSub;
using OpenShock.Common.Results;
using OpenShock.Common.Services.BatchUpdate;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Extensions;
using OpenShock.Internal.Common.Utils;
using OpenShock.LiveControlGateway.Controllers;
using OpenShock.LiveControlGateway.Metrics;
using OpenShock.LiveControlGateway.Mappers;
using OpenShock.Serialization.Gateway;
using Redis.OM.Contracts;
using StackExchange.Redis;

namespace OpenShock.LiveControlGateway.LifetimeManager;

/// <summary>
/// Handles all Business Logic for a single device
/// </summary>
public sealed class HubLifetime : IAsyncDisposable
{
    private volatile HubLifetimeState _state = HubLifetimeState.SettingUp;

    /// <summary>
    /// Current state of the lifetime
    /// </summary>
    public HubLifetimeState State => _state;

    /// <summary>
    /// The current Hub Controller
    /// </summary>
    public IHubController HubController { get; private set; }

    private readonly TimeSpan _waitBetweenTicks;
    private readonly ushort _commandDuration;

    private Dictionary<Guid, ShockerState> _shockerStates = [];
    private readonly CancellationTokenSource _cancellationSource;

    private readonly IDbContextFactory<OpenShockContext> _dbContextFactory;
    private readonly IRedisConnectionProvider _redisConnectionProvider;
    private readonly IRedisPubService _redisPubService;
    private readonly IBatchUpdateService _batchUpdateService;
    private readonly IHubContext<UserHub, IUserHub> _userHub;
    private readonly GatewayMetrics _metrics;
    private readonly ConnectionAuthorityRegistry _authorityRegistry;

    private readonly RedisChannel _deviceMsgChannel;
    private readonly ISubscriber _subscriber;

    private readonly ILogger<HubLifetime> _logger;

    private ImmutableArray<LiveControlController> _liveControlClients = ImmutableArray<LiveControlController>.Empty;
    private readonly SemaphoreSlim _liveControlClientsLock = new(1);

    /// <summary>
    /// Live control clients currently attached to this hub. Lock free: the field is a single
    /// reference to an immutable snapshot, so a reader always sees one consistent version of it.
    /// </summary>
    public int LiveControlClientCount => _liveControlClients.Length;

    private ChannelMessageQueue? _deviceMsgQueue;
    private bool _disposed;

    /// <summary>
    /// Rate limit for the "update loop behind" warning, a hub that is persistently
    /// behind would otherwise log one warning per tick
    /// </summary>
    private static readonly TimeSpan BehindWarningInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SevereLagThreshold = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Severe lag is a gateway-wide stall, so the error is rate limited across all lifetimes, not per hub
    /// </summary>
    private static readonly TimeSpan SevereLagErrorInterval = TimeSpan.FromSeconds(30);

    private static long _lastSevereLagError;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="tps"></param>
    /// <param name="hubController"></param>
    /// <param name="dbContextFactory"></param>
    /// <param name="connectionMultiplexer"></param>
    /// <param name="redisConnectionProvider"></param>
    /// <param name="redisPubService"></param>
    /// <param name="batchUpdateService"></param>
    /// <param name="userHub"></param>
    /// <param name="metrics"></param>
    /// <param name="authorityRegistry"></param>
    /// <param name="logger"></param>
    public HubLifetime([Range(1, 10)] byte tps, IHubController hubController,
        IDbContextFactory<OpenShockContext> dbContextFactory,
        IConnectionMultiplexer connectionMultiplexer,
        IRedisConnectionProvider redisConnectionProvider,
        IRedisPubService redisPubService,
        IBatchUpdateService batchUpdateService,
        IHubContext<UserHub, IUserHub> userHub,
        GatewayMetrics metrics,
        ConnectionAuthorityRegistry authorityRegistry,
        ILogger<HubLifetime> logger)
    {
        HubController = hubController;
        _cancellationSource = new CancellationTokenSource();
        _dbContextFactory = dbContextFactory;
        _redisConnectionProvider = redisConnectionProvider;
        _redisPubService = redisPubService;
        _batchUpdateService = batchUpdateService;
        _userHub = userHub;
        _metrics = metrics;
        _authorityRegistry = authorityRegistry;
        _logger = logger;

        _waitBetweenTicks = TimeSpan.FromMilliseconds(1000.0 / tps);
        _commandDuration = (ushort)(_waitBetweenTicks.TotalMilliseconds * 2.5);

        _subscriber = connectionMultiplexer.GetSubscriber();
        _deviceMsgChannel = RedisChannels.DeviceMessage(hubController.Id);
    }

    /// <summary>
    /// Add a live control client to the lifetime
    /// </summary>
    /// <param name="controller"></param>
    /// <returns></returns>
    public async Task<HubLifetime?> AddLiveControlClient(LiveControlController controller)
    {
        using (await _liveControlClientsLock.LockAsyncScoped())
        {
            if (_liveControlClients.Contains(controller))
            {
                _logger.LogWarning("Client already registered, not sure how this happened, probably a bug");
                return null;
            }

            _liveControlClients = _liveControlClients.Add(controller);
        }

        return this;
    }

    /// <summary>
    /// Remove a live control client from the lifetime
    /// </summary>
    /// <param name="controller"></param>
    /// <returns></returns>
    public async Task<bool> RemoveLiveControlClient(LiveControlController controller)
    {
        using (await _liveControlClientsLock.LockAsyncScoped())
        {
            if (!_liveControlClients.Contains(controller)) return false;
            _liveControlClients = _liveControlClients.Remove(controller);
        }

        return true;
    }

    private async Task DisposeLiveControlClients()
    {
        ImmutableArray<LiveControlController> liveControlClients;
        using (await _liveControlClientsLock.LockAsyncScoped())
        {
            liveControlClients = _liveControlClients;
            _liveControlClients = _liveControlClients.Clear(); // Returns just an empty lol
        }

        try
        {
            await Task.WhenAll(liveControlClients.Select(client => client.HubDisconnected()));
        }
        catch (Exception e)
        {
            // We dont expect any errors here, but if there is a bug then this might happen, and it would be cat
            _logger.LogError(e, "Error disposing live control client");
        }
    }

    /// <summary>
    /// Call on creation to setup shockers for the first time
    /// </summary>
    public async Task<bool> InitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
            await UpdateShockers(db, cancellationToken);
        }
        catch (Exception e)
        {
            // (╯°□°)╯︵ ┻━┻
            _logger.LogError(e, "Error initializing OpenShock Hub lifetime");
            return false;
        }

#pragma warning disable CS4014
        OsTask.Run(UpdateLoop);


        _deviceMsgQueue = await _subscriber.SubscribeAsync(_deviceMsgChannel);
        QueueHelper.ConsumeQueue(_deviceMsgQueue, ConsumeDeviceQueue, _logger, _cancellationSource.Token);
#pragma warning restore CS4014

        _state = HubLifetimeState.Idle; // We are fully setup, we can go back to idle state

        return true;
    }

    private async Task ConsumeDeviceQueue(RedisValue value, CancellationToken cancellationToken)
    {
        DeviceMessage message;
        try
        {
            ReadOnlyMemory<byte> memView = value;
            message = MessagePackSerializer.Deserialize<DeviceMessage>(memView,
                cancellationToken: cancellationToken);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to deserialize DeviceMessage");
            return;
        }

        await DeviceMessage(message);
    }

    private async Task DeviceMessage(DeviceMessage message)
    {
        // DeviceMessagePayload is closed, so a payload type added without a case here is a compile warning
        await (message.Payload switch
        {
            DeviceTriggerPayload trigger => new ValueTask(DeviceMessageTrigger(trigger)),
            DeviceTogglePayload toggle => DeviceMessageToggle(toggle),
            DeviceControlPayload control => DeviceMessageControl(control),
            DeviceOtaInstallPayload { Version: var version } => OtaInstall(version),
        });
    }

    private async Task DeviceMessageTrigger(DeviceTriggerPayload trigger)
    {
        switch (trigger.Type)
        {
            case DeviceTriggerType.DeviceInfoUpdated:
                await UpdateDevice();
                break;
            case DeviceTriggerType.DeviceEmergencyStop:
                await EmergencyStop(); // Ignored bool return
                break;
            case DeviceTriggerType.DeviceReboot:
                await Reboot(); // Ignored bool return
                break;
            default:
                _logger.LogError("Unknown DeviceTriggerType: {TriggerType}", trigger.Type);
                break;
        }
    }

    private async ValueTask DeviceMessageToggle(DeviceTogglePayload toggle)
    {
        switch (toggle.Target)
        {
            case DeviceToggleTarget.CaptivePortal:
                await ControlCaptive(toggle.State);
                break;
            default:
                _logger.LogError("Unknown DeviceToggleTarget: {Target}", toggle.Target);
                break;
        }
    }

    private async ValueTask DeviceMessageControl(DeviceControlPayload control)
    {
        if (control.Controls.Count == 0)
        {
            _logger.LogDebug("DeviceControlPayload had no commands, skipping.");
            return;
        }

        await Control(control.Controls);
    }

    /// <summary>
    /// Swap to a new underlying controller
    /// </summary>
    /// <param name="newController"></param>
    public async Task Swap(IHubController newController)
    {
        var oldController = HubController;

        try
        {
            await oldController.DisconnectOld();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error disposing old controller");
        }

        HubController = newController;

        _state = HubLifetimeState.Idle; // Swap is done, return to (~~monke~~) idle
    }

    /// <summary>
    /// Try to mark the lifetime as swapping
    /// This needs external synchronization
    /// </summary>
    /// <returns>true if the lifetime is not busy, false if it is. Consider rejecting the connection</returns>
    public bool TryMarkSwapping()
    {
        if (_state != HubLifetimeState.Idle) return false;
        _state = HubLifetimeState.Swapping;
        return true;
    }

    /// <summary>
    /// Mark the lifetime as removing
    /// This needs external synchronization
    /// </summary>
    /// <returns>true if the lifetime is not swapping or already removing</returns>
    public bool TryMarkRemoving()
    {
        if (_state is HubLifetimeState.Swapping or HubLifetimeState.Removing) return false;
        _state = HubLifetimeState.Removing;
        return true;
    }

    private async Task UpdateLoop()
    {
        using var timer = new PeriodicTimer(_waitBetweenTicks);
        var lastTick = Stopwatch.GetTimestamp();
        long? lastBehindWarning = null;

        while (await timer.WaitForNextTickAsync(_cancellationSource.Token))
        {
            var now = Stopwatch.GetTimestamp();
            var sinceLastTick = Stopwatch.GetElapsedTime(lastTick, now);
            lastTick = now;

            // PeriodicTimer drops missed ticks, so a gap of two or more periods
            // means Update() couldn't keep up and tick(s) were skipped.
            var dropped = (int)(sinceLastTick.Ticks / _waitBetweenTicks.Ticks) - 1;
            if (dropped >= 1)
            {
                _metrics.UpdateTicksDropped(dropped);

                var late = sinceLastTick - _waitBetweenTicks;
                if (late >= SevereLagThreshold && TryClaimSevereLagError(now))
                {
                    _logger.LogError(
                        "Update loop severely behind, gateway likely stalled: device [{DeviceId}] {LateMs:F1}ms late, ~{Dropped} tick(s) dropped",
                        HubController.Id, late.TotalMilliseconds, dropped);
                }

                if (lastBehindWarning is null ||
                    Stopwatch.GetElapsedTime(lastBehindWarning.Value, now) >= BehindWarningInterval)
                {
                    lastBehindWarning = now;
                    _logger.LogDebug(
                        "Update loop behind for device [{DeviceId}]: ~{Dropped} tick(s) dropped, {LateMs:F1}ms late",
                        HubController.Id, dropped, late.TotalMilliseconds);
                }
            }

            try
            {
                await Update();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error in Update()");
            }
        }
    }

    private static bool TryClaimSevereLagError(long now)
    {
        var last = Interlocked.Read(ref _lastSevereLagError);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < SevereLagErrorInterval) return false;
        return Interlocked.CompareExchange(ref _lastSevereLagError, now, last) == last;
    }

    private async Task Update()
    {
        var now = DateTimeOffset.UtcNow;
        List<ShockerCommand> commandList = [with(capacity: _shockerStates.Count)];
        List<(ShockerState State, LiveFrame Frame)> emittingFrames = [with(capacity: _shockerStates.Count)];

        foreach (var state in _shockerStates.Values)
        {
            // Read once, the command and its stats are both built from this one frame even if another one arrives
            var frame = state.LastFrame;
            if (frame is null || frame.ActiveUntil < now || state.ExclusiveUntil >= now)
            {
                EndBurst(state);
                continue;
            }

            emittingFrames.Add((state, frame));

            commandList.Add(new ShockerCommand
            {
                Model = FbsMapper.ToFbsModelType(state.Model),
                Id = state.RfId,
                Type = FbsMapper.ToFbsCommandType(frame.Type),
                Intensity = frame.Intensity,
                Duration = _commandDuration,
            });
        }

        if (commandList.Count == 0) return;

        // Only log what actually got written to the hub, a tick lost to a closing connection is not activity
        if (!await HubController.SendControl(commandList)) return;

        var tickMs = (long)_waitBetweenTicks.TotalMilliseconds;
        foreach (var (state, frame) in emittingFrames)
        {
            // Each sent tick is one tick interval of activity, a new type or controller starts a new burst
            if (state.Burst is not { } burst || burst.Type != frame.Type || burst.Controller.Id != frame.Controller.Id)
            {
                EndBurst(state);
                burst = state.Burst = new LiveBurst(frame.Type, frame.Controller, now.UtcDateTime);
            }

            burst.AddTick(frame.Intensity, tickMs);
        }
    }

    private void EndBurst(ShockerState state)
    {
        if (state.Burst is not { } burst) return;
        state.Burst = null;

        if (burst.Type == ControlType.Stop) return;

        var log = burst.ToLog(state);
        _batchUpdateService.InsertControlLog(log);
        OsTask.Run(() => _userHub.Clients.User(state.OwnerId.ToString()).Log(burst.Controller, [LiveBurst.ToHubLog(state, log)]));
    }

    /// <summary>
    /// Update all shockers config
    /// </summary>
    public async Task UpdateDevice()
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(_cancellationSource.Token);
        await UpdateShockers(db, _cancellationSource.Token);

        // The live control connections on this hub, and the hub's own socket, look at what they may do again.
        // Not awaited: the commands queued behind this message on the hub's channel must not wait for it.
        _authorityRegistry.Signal(new AuthorityChange(AuthorityChangeKind.Device, HubController.Id));
    }

    /// <summary>
    /// Update all shockers config
    /// </summary>
    private async Task UpdateShockers(OpenShockContext db, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Updating shockers for device [{DeviceId}]", HubController.Id);

        var shockerStates = await db.Shockers.Where(x => x.DeviceId == HubController.Id).Select(x => new ShockerState
        {
            Id = x.Id,
            OwnerId = x.Device.OwnerId,
            Name = x.Name,
            Model = x.Model,
            RfId = x.RfId
        }).ToDictionaryAsync(x => x.Id, x => x, cancellationToken);

        foreach (var (id, state) in _shockerStates)
        {
            if (shockerStates.TryGetValue(id, out var updated)) updated.Burst = state.Burst;
            else EndBurst(state);
        }

        _shockerStates = shockerStates;
    }

    /// <summary>
    /// Receive a control frame by a client, this implies that limits and permissions have been checked before
    /// </summary>
    /// <param name="shocker"></param>
    /// <param name="controller">User sending the frame</param>
    /// <param name="type"></param>
    /// <param name="intensity"></param>
    /// <param name="tps"></param>
    /// <returns></returns>
    public Union3<Success, NotFound, ShockerExclusive> ReceiveFrame(Guid shocker, ControlLogSender controller, ControlType type,
        byte intensity, byte tps)
    {
        if (!_shockerStates.TryGetValue(shocker, out var state)) return new NotFound();
        if (state.ExclusiveUntil > DateTimeOffset.UtcNow)
            return new ShockerExclusive
            {
                Until = state.ExclusiveUntil
            };

        state.LastFrame = new LiveFrame(type, intensity, controller, CalculateActiveUntil(tps));
        return new Success();
    }

    private static DateTimeOffset CalculateActiveUntil(byte tps) =>
        DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1000.0 / tps * 2.5, 250.0));

    /// <summary>
    /// Control from redis, aka a regular command
    /// </summary>
    /// <param name="commands"></param>
    /// <returns></returns>
    public ValueTask Control(IReadOnlyList<ShockerControlCommand> commands)
    {
        List<ShockerCommand> shocksTransformed = [with(capacity: commands.Count)];

        foreach (var command in commands)
        {
            if (!_shockerStates.TryGetValue(command.ShockerId, out var state)) continue;

            state.ExclusiveUntil = command.Exclusive && command.Type != ControlType.Stop
                ? DateTimeOffset.UtcNow.AddMilliseconds(command.Duration)
                : DateTimeOffset.MinValue;

            shocksTransformed.Add(FbsMapper.ToFbsShockerCommand(command));
        }

        return HubController.Control(shocksTransformed);
    }

    /// <summary>
    /// Control from redis
    /// </summary>
    /// <param name="enabled"></param>
    /// <returns></returns>
    public ValueTask ControlCaptive(bool enabled) => HubController.CaptivePortal(enabled);

    /// <summary>
    /// Emergency stop from redis
    /// </summary>
    /// <returns></returns>
    public ValueTask<bool> EmergencyStop() => HubController.EmergencyStop();

    /// <summary>
    /// Ota install from redis
    /// </summary>
    /// <returns></returns>
    public ValueTask OtaInstall(SemVersion semVersion) => HubController.OtaInstall(semVersion);

    /// <summary>
    /// Reboot the device from redis
    /// </summary>
    /// <returns></returns>
    public ValueTask<bool> Reboot() => HubController.Reboot();

    /// <summary>
    /// Update self online status
    /// </summary>
    /// <param name="device"></param>
    /// <param name="data"></param>
    /// <returns></returns>
    public async Task<Union2<Success, OnlineStateUpdated>> Online(Guid device, SelfOnlineData data)
    {
        var deviceOnline = _redisConnectionProvider.RedisCollection<DeviceOnline>();
        var deviceId = device.ToString();
        var online = await deviceOnline.FindByIdAsync(deviceId);
        if (online is null)
        {
            await InsertNewDeviceOnline();
            await _redisPubService.SendDeviceOnlineStatus(device, true);
            return new Success();
        }

        // We cannot rely on the json set anymore, since that also happens with uptime and latency
        // as we don't want to send a device online status every time, we will do it here
        online.BootedAt = data.BootedAt;
        online.LatencyMs = data.LatencyMs;
        
        online.Rssi = data.Rssi;
        online.Country = data.Country;
        online.Ip = data.Ip?.ToString();
        online.Asn = data.Asn;
        online.AsnOrg = data.AsnOrg;

        var sendOnlineStatusUpdate = false;

        // Do we need to send a update to the clients?
        if (online.FirmwareVersion != data.FirmwareVersion ||
            online.Gateway != data.Gateway ||
            online.ConnectedAt != data.ConnectedAt ||
            online.UserAgent != data.UserAgent)
        {
            online.Gateway = data.Gateway;
            online.FirmwareVersion = data.FirmwareVersion;
            online.ConnectedAt = data.ConnectedAt;
            online.UserAgent = data.UserAgent;

            sendOnlineStatusUpdate = true;
        }

        try
        {
            // This can fail, when the key TTL expires while we are updating it, we should catch and try to insert a new one
            await deviceOnline.UpdateAsync(online, Duration.DeviceKeepAliveTimeout);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Failed to update device online status for device [{DeviceId}], trying to insert new",
                device);
            // If this fails, then whatever honestly, we could disconnect the client here
            // but I dont think this is relevant
            await InsertNewDeviceOnline();
            sendOnlineStatusUpdate = true; // In case of there was already a offline message sent to the clients
        }

        if (sendOnlineStatusUpdate)
        {
            await _redisPubService.SendDeviceOnlineStatus(device, true);
            return new OnlineStateUpdated();
        }

        return new Success();

        async Task InsertNewDeviceOnline()
        {
            await deviceOnline.InsertAsync(new DeviceOnline
            {
                Id = device,
                Owner = data.Owner,
                FirmwareVersion = data.FirmwareVersion,
                Gateway = data.Gateway,
                ConnectedAt = data.ConnectedAt,
                UserAgent = data.UserAgent,
                BootedAt = data.BootedAt,
                LatencyMs = data.LatencyMs,
                Rssi = data.Rssi,
                Country = data.Country,
                Ip = data.Ip?.ToString(),
                Asn = data.Asn,
                AsnOrg = data.AsnOrg,
            }, Duration.DeviceKeepAliveTimeout);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        // Cancelling ends UpdateLoop, which disposes its own timer on the way out
        await _cancellationSource.CancelAsync();

        foreach (var state in _shockerStates.Values) EndBurst(state);

        if (_deviceMsgQueue is not null)
        {
            await _deviceMsgQueue.UnsubscribeAsync();
        }

        await DisposeLiveControlClients();
    }
}

/// <summary>
/// Online state updated
/// </summary>
public sealed class OnlineStateUpdated;

/// <summary>
/// Self online data struct
/// </summary>
public readonly struct SelfOnlineData
{
    /// <summary>
    /// Man why do I need a constructor for this wtf
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="gateway"></param>
    /// <param name="firmwareVersion"></param>
    /// <param name="connectedAt"></param>
    /// <param name="bootedAt"></param>
    /// <param name="userAgent"></param>
    /// <param name="latencyMs"></param>
    /// <param name="rssi"></param>
    public SelfOnlineData(
        Guid owner,
        string gateway,
        SemVersion firmwareVersion,
        DateTimeOffset connectedAt,
        string userAgent,
        DateTimeOffset bootedAt,
        ushort? latencyMs = null,
        int? rssi = null)
    {
        Owner = owner;
        Gateway = gateway;
        FirmwareVersion = firmwareVersion;
        ConnectedAt = connectedAt;
        UserAgent = userAgent;
        BootedAt = bootedAt;
        LatencyMs = latencyMs;
        Rssi = rssi;
    }

    /// <summary>
    /// The owner of the device
    /// </summary>
    public required Guid Owner { get; init; }

    /// <summary>
    /// Our gateway fqdn
    /// </summary>
    public required string Gateway { get; init; }

    /// <summary>
    /// Firmware version sent by the hub
    /// </summary>
    public required SemVersion FirmwareVersion { get; init; }

    /// <summary>
    /// When the websocket connected
    /// </summary>
    public required DateTimeOffset ConnectedAt { get; init; }

    /// <summary>
    /// Raw useragent
    /// </summary>
    public string? UserAgent { get; init; } = null;

    /// <summary>
    /// Hub uptime
    /// </summary>
    public DateTimeOffset BootedAt { get; init; }

    /// <summary>
    /// Measured latency
    /// </summary>
    public ushort? LatencyMs { get; init; } = null;

    /// <summary>
    /// Wifi rssi
    /// </summary>
    public int? Rssi { get; init; } = null;
    
    /// <summary>
    /// Country code if available
    /// </summary>
    public string? Country { get; init; } = null;
    
    /// <summary>
    /// Remote ip address
    /// </summary>
    public IPAddress? Ip { get; init; } = null;

    /// <summary>
    /// Autonomous system number of the remote ip, if GeoIP is available
    /// </summary>
    public long? Asn { get; init; } = null;

    /// <summary>
    /// Organization owning <see cref="Asn"/>
    /// </summary>
    public string? AsnOrg { get; init; } = null;
}
