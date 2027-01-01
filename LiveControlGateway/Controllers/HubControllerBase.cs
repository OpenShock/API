using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Security.Claims;
using FlatSharp;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using OpenShock.Common.Authentication;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Results;
using OpenShock.Common.Services.Geo;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Errors;
using OpenShock.LiveControlGateway.LifetimeManager;
using OpenShock.LiveControlGateway.Metrics;
using OpenShock.LiveControlGateway.Options;
using OpenShock.LiveControlGateway.Websocket;
using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.Hubs;
using SemVersion = OpenShock.Common.Models.SemVersion;
using Timer = System.Timers.Timer;

namespace OpenShock.LiveControlGateway.Controllers;

/// <summary>
/// Basis for the hub controllers, shares common functionality
/// </summary>
/// <typeparam name="TIn">The type we are receiving / deserializing</typeparam>
/// <typeparam name="TOut">The type we are sending out / serializing</typeparam>
public abstract class HubControllerBase<TIn, TOut> : FlatbuffersWebsocketBaseController<TIn, TOut>, IHubController, IActionFilter, IAuthorizedConnection where TIn : class, IFlatBufferSerializable where TOut : class, IFlatBufferSerializable
{
    /// <summary>
    /// The current hub
    /// </summary>
    protected Guid CurrentHubId = Guid.Empty;
    protected Guid CurrentHubOwnerId = Guid.Empty;
    
    /// <summary>
    /// Service provider
    /// </summary>
    protected readonly IServiceProvider ServiceProvider;

    /// <summary>
    /// Hub lifetime
    /// </summary>
    /// <exception cref="InvalidOperationException"></exception>
    [field: AllowNull, MaybeNull]
    protected HubLifetime HubLifetime
    {
        get => field ?? throw new InvalidOperationException("Hub lifetime is null but was tried to access");
        private set;
    }

    private readonly LcgOptions _options;

    private readonly HubLifetimeManager _hubLifetimeManager;

    private readonly GatewayMetrics _metrics;

    private readonly Timer _keepAliveTimeoutTimer = new(Duration.DeviceKeepAliveInitialTimeout);
    private DateTimeOffset _connected = DateTimeOffset.UtcNow;
    private string? _userAgent;

    private const string AuthorityRevokedDescription = "Hub authentication is no longer valid";

    /// <summary>The token the hub authenticated with. The hub may stay connected only while this is still its token.</summary>
    private string? _hubToken;

    /// <summary>
    /// This socket's handle in the <see cref="ConnectionAuthorityRegistry"/>. The registry closes the socket when the
    /// hub is deleted, its token is regenerated, or its owner is deactivated.
    /// </summary>
    private ConnectionHandle? _authority;

    /// <inheritdoc cref="IHubController.Id" />
    public override Guid Id => CurrentHubId;

    /// <inheritdoc />
    public IpEnrichmentData? IpInfo { get; private set; }
    
    /// <summary>
    /// Authentication context
    /// </summary>
    /// <param name="context"></param>
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        var identity = User.GetOpenShockHubIdentity();
        CurrentHubId = identity.GetClaimValueAsGuid(OpenShockAuthClaims.HubId);
        CurrentHubOwnerId = identity.GetClaimValueAsGuid(ClaimTypes.NameIdentifier);
        if (HttpContext.TryGetHubTokenFromHeader(out var hubToken)) _hubToken = hubToken;
    }

    Task IAuthorizedConnection.CloseAsync(RevokeReason reason) => CloseRevoked(reason, AuthorityRevokedDescription);

    /// <summary>
    /// Closes the socket if it was revoked between the precondition check and the socket being accepted. At that
    /// point there was no open socket for the registry to close.
    /// </summary>
    protected override Task SendInitialData() =>
        _authority?.RevokeReason is RevokeReason reason ? CloseRevoked(reason, AuthorityRevokedDescription) : Task.CompletedTask;

    /// <summary>
    /// Authentication context
    /// </summary>
    /// <param name="context"></param>
    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    /// <summary>
    /// Base for hub websocket controllers
    /// </summary>
    /// <param name="incomingSerializer"></param>
    /// <param name="outgoingSerializer"></param>
    /// <param name="hubLifetimeManager"></param>
    /// <param name="serviceProvider"></param>
    /// <param name="options"></param>
    /// <param name="logger"></param>
    protected HubControllerBase(
        ISerializer<TIn> incomingSerializer,
        ISerializer<TOut> outgoingSerializer,
        HubLifetimeManager hubLifetimeManager,
        IServiceProvider serviceProvider,
        LcgOptions options,
        ILogger<FlatbuffersWebsocketBaseController<TIn, TOut>> logger
        ) : base(logger, incomingSerializer, outgoingSerializer)
    {
        _hubLifetimeManager = hubLifetimeManager;
        ServiceProvider = serviceProvider;
        _options = options;
        _metrics = serviceProvider.GetRequiredService<GatewayMetrics>();
        _keepAliveTimeoutTimer.Elapsed += async (_, _) =>
        {
            try
            {
                Logger.LogInformation("Keep alive timeout reached, closing websocket connection");
                await ForceClose(WebSocketCloseStatus.ProtocolError, "Keep alive timeout reached");
                WebSocket?.Abort();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error while closing websocket connection from keep alive timeout");
            }
        };
        _keepAliveTimeoutTimer.Start();
    }


    private SemVersion? _firmwareVersion;

    /// <inheritdoc />
    protected override async Task<SuccessOrProblem> ConnectionPrecondition()
    {
        _connected = DateTimeOffset.UtcNow;

        if (HttpContext.Request.Headers.TryGetValue("Firmware-Version", out var header) &&
            SemVersion.TryParse(header, out var version))
        {
            _firmwareVersion = version;
        }
        else
        {
            return WebsocketError.WebsocketHubFirmwareVersionInvalid;
        }
        
        _userAgent = HttpContext.Request.Headers.UserAgent.ToString().Truncate(256);

        // Resolved before the lifetime is added, so the connect attempt metric already carries it.
        IpInfo = ServiceProvider.GetRequiredService<IIpEnrichmentService>().Enrich(HttpContext.GetRemoteIP());

        // Register with the connection authority. From here on, a change to the hub or its owner reaches this
        // socket. Registering also checks the hub once, which catches a change made since it authenticated.
        // This runs before the hub lifetime is created, so a refused hub leaves no lifetime behind.
        if (_hubToken is null) return AuthResultError.HeaderMissingOrInvalid;

        var (authority, authorityResult) = await ServiceProvider.GetRequiredService<ConnectionAuthorityRegistry>().RegisterAsync(
            new HubSocketSubject(CurrentHubId, CurrentHubOwnerId, _hubToken), this);
        _authority = authority;

        switch (authorityResult)
        {
            case RefreshResult.Revoked when authority.RevokeReason == RevokeReason.AccessLost:
                return AuthResultError.TokenInvalid;
            case RefreshResult.Revoked:
            case RefreshResult.Failed:
                // The hub's access could not be read. Its token was not rejected.
                return ExceptionError.Exception;
        }

        var hubLifetimeResult = await _hubLifetimeManager.TryAddDeviceConnection(5, this, LinkedToken);

        // The hub was revoked while its lifetime was being set up. There was no open socket to close then.
        if (authority.RevokeReason is RevokeReason revokeReason) return revokeReason == RevokeReason.AccessLost ? AuthResultError.TokenInvalid : ExceptionError.Exception;

        switch (hubLifetimeResult)
        {
            case HubLifetimeManager.Busy:
                Logger.LogWarning("Hub lifetime busy, closing connection");
                return WebsocketError.WebsocketHubLifetimeBusy;
            case Error:
                Logger.LogError("Hub lifetime error, closing connection");
                return ExceptionError.Exception;
            case HubLifetime hubLifetime:
                HubLifetime = hubLifetime;
                break;
            // A switch statement is not exhaustiveness-checked, so without this an unhandled case would
            // fall through to returning Success with no lifetime assigned and only fail later on first access.
            default:
                throw new UnreachableException();
        }

        return new Success();
    }
    
    private bool _unregistered;
    
    /// <summary>
    /// When the connection is destroyed
    /// </summary>
    protected override async Task UnregisterConnection()
    {
        if (_unregistered)
            return;
        _unregistered = true;
        
        await _hubLifetimeManager.RemoveDeviceConnection(this);
    }

    private HubOtaSession? _ota;

    private protected Task HandleOta(OtaEvent message, CancellationToken ct)
    {
        _ota ??= new HubOtaSession(CurrentHubId,
            ServiceProvider.GetRequiredService<IHubContext<UserHub, IUserHub>>().Clients.User(CurrentHubOwnerId.ToString()),
            ServiceProvider.GetRequiredService<IServiceScopeFactory>(), Logger);
        return _ota.Handle(message, ct);
    }

    protected abstract TOut ControlMessage(List<HubCommand> commands);

    /// <inheritdoc />
    [NonAction]
    public ValueTask Control(List<HubCommand> controlCommands) =>
        QueueMessage(ControlMessage(controlCommands), Duration.HubControlMaxQueueAge);

    /// <inheritdoc />
    [NonAction]
    public Task<bool> SendControl(List<HubCommand> controlCommands) =>
        SendMessage(ControlMessage(controlCommands));

    /// <inheritdoc />
    [NonAction]
    public abstract ValueTask CaptivePortal(bool enable);

    /// <inheritdoc />
    [NonAction]
    public abstract ValueTask<bool> EmergencyStop();

    /// <inheritdoc />
    [NonAction]
    public abstract ValueTask OtaInstall(SemVersion version);

    /// <inheritdoc />
    [NonAction]
    public abstract ValueTask<bool> Reboot();

    /// <inheritdoc />
    [NonAction]
    public async Task DisconnectOld()
    {
        if (WebSocket is null)
            return;

        await ForceClose(WebSocketCloseStatus.NormalClosure, "Hub is connecting from a different location");
    }

    private static DateTimeOffset? GetBootedAtFromUptimeMs(ulong uptimeMs)
    {
        const ulong hundredYears = 100UL * 365UL * 24UL * 60UL * 60UL * 1000UL;
        if (uptimeMs > hundredYears) return null; // Sure, dude...
        
        var uptimeMsFp = (double)uptimeMs;
        
        var maxUptimeMs = ApiHardLimits.FirmwareMaxUptime.TotalMilliseconds;
        if (uptimeMsFp > maxUptimeMs) return null; // Yeah, ok bro.

        return DateTimeOffset.UtcNow.Subtract(TimeSpan.FromMilliseconds(uptimeMsFp));
    }
    
    /// <summary>
    /// Keep the hub online
    /// </summary>
    protected async Task<bool> SelfOnline(ulong uptimeMs, ushort? latency = null, int? rssi = null)
    {
        var bootedAt = GetBootedAtFromUptimeMs(uptimeMs);
        if (!bootedAt.HasValue)
        {
            Logger.LogWarning("Client attempted to abuse reported boot time, uptime indicated that hub [{HubId}] booted prior to 2024", CurrentHubId);
            return false;
        }
        
        Logger.LogDebug("Received keep alive from hub [{HubId}]", CurrentHubId);

        // Reset the keep alive timeout
        _keepAliveTimeoutTimer.Interval = Duration.DeviceKeepAliveTimeout.TotalMilliseconds;

        if (latency.HasValue) _metrics.HubLatency(latency.Value, this);
        
        await HubLifetime.Online(CurrentHubId, new SelfOnlineData
        {
            Owner = CurrentHubOwnerId,
            Gateway = _options.GetPublicNodeId(),
            FirmwareVersion = _firmwareVersion!,
            ConnectedAt = _connected,
            UserAgent = _userAgent,
            BootedAt = bootedAt.Value,
            LatencyMs = latency,
            Rssi = rssi,
            Country = HttpContext.GetCFIPCountry(),
            Ip = HttpContext.GetRemoteIP(),
            Asn = IpInfo?.Asn,
            AsnOrg = IpInfo?.AsnOrg
        });

        return true;
    }
    
    /// <inheritdoc />
    protected override ValueTask DisposeControllerAsync()
    {
        Logger.LogTrace("Disposing controller timer");
        _keepAliveTimeoutTimer.Dispose();
        _authority?.Dispose();
        return base.DisposeControllerAsync();
    }

}
