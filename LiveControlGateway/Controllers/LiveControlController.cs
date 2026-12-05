using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket;
using OpenShock.Common.Models.WebSocket.LCG;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.Common.Websocket;
using OpenShock.Internal.Common.Constants;
using OpenShock.Internal.Common.Errors;
using OpenShock.Internal.Common.Utils;
using OpenShock.LiveControlGateway.LifetimeManager;
using OpenShock.LiveControlGateway.Metrics;
using JsonOptions = OpenShock.Common.JsonSerialization.JsonOptions;
using Results = OpenShock.Common.Results;
using Timer = System.Timers.Timer;

namespace OpenShock.LiveControlGateway.Controllers;

/// <summary>
/// Live control controller
/// </summary>
[ApiController]
[Route("/{version:apiVersion}/ws/live/{hubId:guid}")]
[ApiVersion(1)]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.UserSessionApiTokenCombo)]
[TokenPermission(PermissionType.Shockers_Use)]
public sealed class LiveControlController : WebsocketBaseController<LiveControlResponse<LiveResponseType>>,
    IActionFilter, IAuthorizedConnection
{
    private readonly HubLifetimeManager _hubLifetimeManager;
    private readonly IDbContextFactory<OpenShockContext> _dbContextFactory;
    private readonly ConnectionAuthorityRegistry _authorityRegistry;
    private readonly ILogger<LiveControlController> _logger;
    private readonly GatewayMetrics _metrics;

    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);

    private User _currentUser = null!;
    private ControlLogSender _logSender = null!;

    /// <summary>
    /// Id of the API token used to authenticate, if any. Null when authenticated via a user session.
    /// </summary>
    private Guid? _tokenId;

    /// <summary>
    /// The session token used to authenticate, if any. Null when authenticated via an API token.
    /// </summary>
    private string? _sessionToken;

    /// <summary>
    /// This connection in the <see cref="ConnectionAuthorityRegistry"/>, which keeps what it may do current: the
    /// token's pause state and limits and the shockers it may control. It also closes the connection once the
    /// session, token or account it depends on may no longer control. Set before the socket is accepted.
    /// </summary>
    private ConnectionHandle? _authority;

    private ConnectionHandle Authority =>
        _authority ?? throw new InvalidOperationException("Connection authority is null but was accessed");

    /// <summary>
    /// ID of the connected hub
    /// </summary>
    public Guid? HubId { get; private set; }

    private byte _tps = 10;
    private long _pingTimestamp = Stopwatch.GetTimestamp();
    private ushort _latencyMs;
    private HubLifetime? _hubLifetime;

    private HubLifetime HubLifetime =>
        _hubLifetime ?? throw new InvalidOperationException("Hub lifetime is null but was accessed");

    /// <summary>
    /// Connection Id for this connection, unique and random per connection
    /// </summary>
    public Guid ConnectionId { get; } = Guid.CreateVersion7();

    private readonly Timer _pingTimer = new(PingInterval);

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="logger"></param>
    /// <param name="dbContextFactory"></param>
    /// <param name="authorityRegistry"></param>
    /// <param name="hubLifetimeManager"></param>
    /// <param name="metrics"></param>
    public LiveControlController(HubLifetimeManager hubLifetimeManager, IDbContextFactory<OpenShockContext> dbContextFactory, ConnectionAuthorityRegistry authorityRegistry, GatewayMetrics metrics, ILogger<LiveControlController> logger) : base(logger)
    {
        _hubLifetimeManager = hubLifetimeManager;
        _dbContextFactory = dbContextFactory;
        _authorityRegistry = authorityRegistry;
        _metrics = metrics;
        _logger = logger;
        
        _pingTimer.Elapsed += (_, _) => OsTask.Run(SendPing);
    }

    
    private bool _unregistered;

    /// <inheritdoc />
    protected override async Task UnregisterConnection()
    {
        if (Interlocked.Exchange(ref _unregistered, true))
            return;

        if (_hubLifetime is null) return;
        if (!await _hubLifetime.RemoveLiveControlClient(this))
        {
            _logger.LogError("Failed to remove live control client from hub lifetime {HubId} {CurrentUserId}", HubId,
                _currentUser.Id);
        }
    }

    /// <summary>
    /// We get the id from the route, check if its valid, check if the user has access to the shocker / hub
    /// </summary>
    /// <returns></returns>
    protected override async Task<Results.SuccessOrProblem> ConnectionPrecondition()
    {
        if (HttpContext.GetRouteValue("hubId") is not string param || !Guid.TryParse(param, out var id))
        {
            return WebsocketError.WebsocketLiveControlHubIdInvalid;
        }

        HubId = id;

        Guid? ownerId;
        await using (var db = await _dbContextFactory.CreateDbContextAsync())
        {
            ownerId = await db.Devices
                .Where(x => x.Id == HubId && x.Owner.UserDeactivation == null && (x.OwnerId == _currentUser.Id || x.Shockers.Any(y =>
                    y.UserShares.Any(z => z.SharedWithUserId == _currentUser.Id && z.AllowLiveControl))))
                .Select(x => (Guid?)x.OwnerId)
                .FirstOrDefaultAsync();
        }

        if (ownerId is null)
        {
            return WebsocketError.WebsocketLiveControlHubNotFound;
        }

        // From here on a change to the session, token, account or shares reaches this connection. Registering also
        // reads what it may do for the first time, which covers a change made since it authenticated.
        var (authority, authorityResult) = await _authorityRegistry.RegisterAsync(new ConnectionSubject
        {
            Kind = ConnectionKind.LiveControl,
            UserId = _currentUser.Id,
            ApiTokenId = _tokenId,
            SessionToken = _sessionToken,
            SessionId = _sessionToken is null ? null : SessionIds.FromToken(_sessionToken),
            DeviceId = id,
            DeviceOwnerId = ownerId
        }, this);
        _authority = authority;

        switch (authorityResult)
        {
            case RefreshResult.Revoked:
                return WebsocketError.WebsocketLiveControlHubNotFound;
            case RefreshResult.Failed:
                return ExceptionError.Exception;
        }

        if (HttpContext.Request.Query.TryGetValue("tps", out var requestedTps))
        {
            if (requestedTps.Count == 1)
            {
                var firstElement = requestedTps[0];
                if (byte.TryParse(firstElement, out var tps))
                {
                    _tps = Math.Clamp(tps, (byte)1, (byte)10);
                }
            }
        }

        var hubLifetimeResult = await _hubLifetimeManager.AddLiveControlConnection(this);

        switch (hubLifetimeResult)
        {
            case Results.NotFound:
                _logger.LogDebug("No such hub with id [{HubId}] connected", HubId);
                _metrics.LiveControlAttempt(GatewayMetrics.LiveControlOutcome.HubNotFound);
                return WebsocketError.WebsocketLiveControlHubNotConnected;
            case HubLifetimeManager.Busy:
                _logger.LogDebug("Hub is busy, cannot connect [{HubId}]", HubId);
                _metrics.LiveControlAttempt(GatewayMetrics.LiveControlOutcome.HubBusy);
                return WebsocketError.WebsocketLiveControlHubLifetimeBusy;
            case HubLifetime hubLifetime:
                _hubLifetime = hubLifetime;
                break;
            // A switch statement is not exhaustiveness-checked, so without this an unhandled case would
            // fall through to reporting Connected with a null lifetime and only fail later on first access.
            default:
                throw new UnreachableException();
        }

        _metrics.LiveControlAttempt(GatewayMetrics.LiveControlOutcome.Connected);

        return new Results.Success();
    }

    /// <summary>
    /// Authentication context
    /// </summary>
    /// <param name="context"></param>
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        _currentUser = GetRequiredItem<User>();
        _logSender = new ControlLogSender
        {
            Id = _currentUser.Id,
            Name = _currentUser.Name,
            Image = _currentUser.GetImageUrl(),
            CustomName = null,
            ConnectionId = HttpContext.Connection.Id,
            AdditionalItems = []
        };

        // When authenticated via an API token, the token may scope/pause shocker control.
        // Session auth carries no such limits.
        if (GetOptionalItem<ApiToken>() is { } apiToken)
        {
            _tokenId = apiToken.Id;
        }
        else if (HttpContext.TryGetUserSessionToken(out var sessionToken))
        {
            _sessionToken = sessionToken;
        }
    }

    /// <summary>
    /// The registry replaces <see cref="ConnectionHandle.Grant"/> as a whole and frames read it from there, so
    /// there is nothing to apply here and no grant this connection cannot go on under.
    /// </summary>
    bool IAuthorizedConnection.TryApplyGrant(Grant grant) => true;

    /// <summary>
    /// The session, token or account this connection depends on may no longer control. The registry has already
    /// marked it revoked, which drops every frame; this closes the socket.
    /// </summary>
    async Task IAuthorizedConnection.CloseAsync()
    {
        // Not accepted yet when this happens while connecting; SendInitialData closes it then.
        if (WebSocket is null) return;

        await ForceClose(WebSocketCloseStatus.PolicyViolation, "Authentication is no longer valid");
    }

    /// <summary>
    /// Post action context
    /// </summary>
    /// <param name="context"></param>
    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    /// <inheritdoc />
    public override Guid Id => HubId ?? throw new Exception("Hub id is null");

    /// <inheritdoc />
    protected override async Task SendInitialData()
    {
        Logger.LogDebug("Starting ping timer...");
        _pingTimer.Start();

        // Revoked after the precondition but before the socket was accepted, when there was nothing to close.
        if (Authority.IsRevoked)
        {
            await ForceClose(WebSocketCloseStatus.PolicyViolation, "Authentication is no longer valid");
            return;
        }

        await QueueMessage(new LiveControlResponse<LiveResponseType>
        {
            ResponseType = LiveResponseType.TPS,
            Data = new TpsData
            {
                Client = _tps
            }
        });

        await QueueMessage(new LiveControlResponse<LiveResponseType>
        {
            ResponseType = LiveResponseType.DeviceConnected
        });
    }

    /// <inheritdoc />
    protected override async Task<bool> HandleReceive(CancellationToken cancellationToken)
    {
        var message = await JsonWebSocketUtils.ReceiveFullMessageAsyncNonAlloc<BaseRequest<LiveRequestType>>(
            WebSocket!,
            LinkedToken
            );

        switch (message)
        {
            case DeserializeFailed failed:
                Logger.LogWarning(failed.Exception, "Deserialization failed for websocket message");
                await ForceClose(WebSocketCloseStatus.InvalidPayloadData, "Invalid json message received");
                return false;
            case Results.WebsocketClosure:
                Logger.LogTrace("Client sent closure");
                return false;
            default:
                var request = (BaseRequest<LiveRequestType>?)message.Value;
                if (request?.Data is null)
                {
                    Logger.LogWarning("Received null data from client");
                    await ForceClose(WebSocketCloseStatus.InvalidPayloadData, "Invalid json message received");
                    return false;
                }

                await ProcessResult(request);

                return true;
        }
    }

    private Task ProcessResult(BaseRequest<LiveRequestType> request)
        => request.RequestType switch
        {
            LiveRequestType.Pong => IntakePong(request.Data),
            LiveRequestType.Frame => IntakeFrame(request.Data),
            LiveRequestType.BulkFrame => IntakeBulkFrame(request.Data),
            _ => QueueMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.RequestTypeNotFound
            }).AsTask()
        };

    /// <summary>
    /// Pong callback from the client, we can calculate latency from this
    /// </summary>
    private async Task IntakePong(JsonDocument? _)
    {
        Logger.LogTrace("Intake pong");

        // Received pong without sending ping, this could be abusing the pong endpoint.
        if (_pingTimestamp == 0)
        {
            // TODO: Kick or warn client.
            return;
        }

        _latencyMs =
            (ushort)Math.Min(Stopwatch.GetElapsedTime(_pingTimestamp).TotalMilliseconds,
                ushort.MaxValue); // If someone has a ping higher than 65 seconds, they are messing with us. Cap it to 65 seconds
        _pingTimestamp = 0;

        _metrics.LiveControlLatency(_latencyMs);

        if (Logger.IsEnabled(LogLevel.Trace))
            Logger.LogTrace("Latency: {Latency}ms", _latencyMs);

        await QueueMessage(new LiveControlResponse<LiveResponseType>
        {
            ResponseType = LiveResponseType.LatencyAnnounce,
            Data = new LatencyAnnounceData
            {
                DeviceLatency = 0, // TODO: Implement hub latency calculation
                OwnLatency = _latencyMs
            }
        });
    }

    /// <summary>
    /// Intake bulk frame
    /// </summary>
    /// <param name="requestData"></param>
    /// <returns></returns>
    private async Task IntakeBulkFrame(JsonDocument? requestData)
    {
        ClientLiveFrame[]? frames;
        try
        {
            frames = requestData?.Deserialize<ClientLiveFrame[]>(JsonOptions.Default);

            if (frames is not { Length: > 0 })
            {
                Logger.LogWarning("Error while deserializing bulk frame");
                await QueueMessage(new LiveControlResponse<LiveResponseType>
                {
                    ResponseType = LiveResponseType.InvalidData
                });
                return;
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Error while deserializing frame");
            await QueueMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.InvalidData
            });
            return;
        }

        var task = Task.WhenAll(frames.Select(ProcessFrameInternal));

        try
        {
            await task;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Exception while processing bulk frame. One or more intake frame tasks failed");
        }
    }

    /// <summary>
    /// Intake frame
    /// </summary>
    /// <param name="requestData"></param>
    private async Task IntakeFrame(JsonDocument? requestData)
    {
        Logger.LogTrace("Intake frame");
        ClientLiveFrame? frame;
        try
        {
            frame = requestData?.Deserialize<ClientLiveFrame>(JsonOptions.Default);

            if (frame is null)
            {
                Logger.LogWarning("Error while deserializing frame");
                await QueueMessage(new LiveControlResponse<LiveResponseType>
                {
                    ResponseType = LiveResponseType.InvalidData
                });
                return;
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Error while deserializing frame");
            await QueueMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.InvalidData
            });
            return;
        }

        Logger.LogTrace("Frame: {@Frame}", frame);

        await ProcessFrameInternal(frame);
    }

    private async Task ProcessFrameInternal(ClientLiveFrame frame)
    {
        // The socket is being closed because what it depends on was revoked.
        var authority = Authority;
        if (authority.IsRevoked) return;

        // Read once: everything below is decided from this one grant even if it is replaced meanwhile.
        var grant = authority.Grant;
        if (grant is null) return;

        // An expired token may not control, even though nothing announces the expiry. Looking again closes the socket.
        if (grant.IsExpired(DateTime.UtcNow))
        {
            authority.RequestRefresh();
            return;
        }

        // A paused API token may not send any control, mirroring the /shockers/control endpoint.
        if (grant.Token is { Paused: true })
        {
            _metrics.Frame(GatewayMetrics.FrameOutcome.TokenPaused, frame.Type);
            await QueueMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.TokenPaused
            });

            return;
        }

        var permCheck = CheckFramePermissions(grant, frame.Shocker, frame.Type);
        await (permCheck switch
        {
            SharePermsAndLimits perms => ForwardFrame(frame, perms, grant.Token?.Limits),
            Results.NotFound => RejectFrame(frame, GatewayMetrics.FrameOutcome.ShockerNotFound, LiveResponseType.ShockerNotFound),
            LiveNotEnabled => RejectFrame(frame, GatewayMetrics.FrameOutcome.LiveNotEnabled, LiveResponseType.ShockerMissingLivePermission),
            NoPermission => RejectFrame(frame, GatewayMetrics.FrameOutcome.NoPermission, LiveResponseType.ShockerMissingPermission),
            ShockerPaused => RejectFrame(frame, GatewayMetrics.FrameOutcome.ShockerPaused, LiveResponseType.ShockerPaused)
        });
    }

    private async Task RejectFrame(ClientLiveFrame frame, string outcome, LiveResponseType responseType)
    {
        _metrics.Frame(outcome, frame.Type);
        await QueueMessage(new LiveControlResponse<LiveResponseType>
        {
            ResponseType = responseType
        });
    }

    private async Task ForwardFrame(ClientLiveFrame frame, SharePermsAndLimits perms, ApiTokenControlLimits? tokenLimits)
    {
        // Apply the token's intensity scoping first (if any), then clamp to the shocker and share limits.
        var scopedIntensity = tokenLimits?.ApplyIntensity(frame.Intensity) ?? frame.Intensity;
        var intensity = ControlLimitUtils.ClampIntensity(scopedIntensity, perms.Intensity);

        var result = HubLifetime.ReceiveFrame(frame.Shocker, _logSender, frame.Type, intensity, _tps);

        switch (result)
        {
            case Results.Success:
                _metrics.Frame(GatewayMetrics.FrameOutcome.Accepted, frame.Type);
                Logger.LogTrace("Successfully received frame");
                break;
            case Results.NotFound:
                _metrics.Frame(GatewayMetrics.FrameOutcome.ShockerNotFound, frame.Type);
                await QueueMessage(new LiveControlResponse<LiveResponseType>
                {
                    ResponseType = LiveResponseType.ShockerNotFound
                });
                break;
            case ShockerExclusive shockerExclusive:
                _metrics.Frame(GatewayMetrics.FrameOutcome.ShockerExclusive, frame.Type);
                await QueueMessage(new LiveControlResponse<LiveResponseType>
                {
                    ResponseType = LiveResponseType.ShockerExclusive,
                    Data = shockerExclusive.Until
                });
                break;
            // See the note on the ConnectionPrecondition switch above.
            default:
                throw new UnreachableException();
        }
    }

    private Results.Union5<SharePermsAndLimits, Results.NotFound, LiveNotEnabled, NoPermission, ShockerPaused> CheckFramePermissions(Grant grant, Guid shocker, ControlType controlType)
    {
        if (grant.Shockers is null || !grant.Shockers.TryGetValue(shocker, out var shockerShare)) return new Results.NotFound();

        if (shockerShare.Paused) return new ShockerPaused();
        if (!PermissionUtils.IsAllowed(controlType, true, shockerShare.PermsAndLimits)) return new NoPermission();

        return shockerShare.PermsAndLimits;
    }


    /// <summary>
    /// Send a ping to the client, the client should respond with a pong
    /// </summary>
    private async Task SendPing()
    {
        if (WebSocket is not { State: WebSocketState.Open }) return;

        if (_authority is not { IsRevoked: false }) return;

        if (Logger.IsEnabled(LogLevel.Debug))
            Logger.LogDebug("Sending ping to live control user [{UserId}] for hub [{HubId}]", _currentUser.Id,
                Id);

        _pingTimestamp = Stopwatch.GetTimestamp();
        await QueueMessage(new LiveControlResponse<LiveResponseType>
        {
            ResponseType = LiveResponseType.Ping,
            Data = new LcgLiveControlPing
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        });
    }

    /// <summary>
    /// Called by a hub lifetime when the hub is disconnected and this controller needs to die
    /// </summary>
    [NonAction]
    public async Task HubDisconnected()
    {
        Interlocked.Exchange(ref _unregistered, true);
        _unregistered = true; // The hub lifetime has already unregistered us

        Logger.LogTrace("Hub disconnected, disposing controller");

        Channel.Writer.TryComplete(); // Complete the channel so we stop sending messages

        try
        {
            await SendWebSocketMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.DeviceNotConnected,
            }, WebSocket!, LinkedToken);

            
            await ForceClose(WebSocketCloseStatus.NormalClosure, "Hub is disconnected");
        }
        catch (Exception e)
        {
            // We don't really care if this fails
            Logger.LogDebug(e, "Error while sending disconnect message or closing websocket");
        }
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeControllerAsync()
    {
        Logger.LogTrace("Disposing controller timer");
        _pingTimer.Dispose();

        _authority?.Dispose();

        await base.DisposeControllerAsync();
    }
}

/// <summary>
/// Union case
/// </summary>
public sealed class LiveNotEnabled;

/// <summary>
/// Union case
/// </summary>
public sealed class NoPermission;

/// <summary>
/// Union case
/// </summary>
public sealed class ShockerPaused;
