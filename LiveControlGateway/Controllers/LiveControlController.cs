using System.Collections.Frozen;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket;
using OpenShock.Common.Models.WebSocket.LCG;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Session;
using OpenShock.Common.Utils;
using OpenShock.Common.Websocket;
using OpenShock.Internal.Common.Constants;
using OpenShock.Internal.Common.Utils;
using OpenShock.LiveControlGateway.LifetimeManager;
using OpenShock.LiveControlGateway.Metrics;
using OpenShock.LiveControlGateway.Models;
using OpenShock.LiveControlGateway.PubSub;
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
    IActionFilter
{
    private readonly HubLifetimeManager _hubLifetimeManager;
    private readonly IDbContextFactory<OpenShockContext> _dbContextFactory;
    private readonly ApiTokenUpdateSubscriber _tokenUpdateSubscriber;
    private readonly LiveControlRevocationSubscriber _revocationSubscriber;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeSpan _revalidationInterval;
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
    /// What the API token used to authenticate currently grants, replaced as a whole when it changes.
    /// Null when authenticated via a user session (no token limits apply).
    /// </summary>
    private TokenState? _tokenState;

    private sealed record TokenState(bool Paused, ApiTokenControlLimits Limits, DateTime? ValidUntil)
    {
        public static TokenState From(ApiToken token) =>
            new(token.ShockerControlPaused, ApiTokenControlLimits.FromToken(token), token.ValidUntil);

        public bool IsExpired(DateTime now) => ValidUntil is { } validUntil && validUntil < now;
    }

    /// <summary>
    /// The session token used to authenticate, if any. Null when authenticated via an API token.
    /// </summary>
    private string? _sessionToken;

    /// <summary>
    /// Set once the session or token this connection authenticated with may no longer control.
    /// Every frame after that is dropped while the socket is being closed.
    /// </summary>
    private int _revokedFlag;

    private bool Revoked => Volatile.Read(ref _revokedFlag) != 0;

    private int _revalidating;
    private long _lastValidated;

    /// <summary>
    /// The token state and the shocker permissions each have more than one writer that reads the database and then
    /// installs what it read (the token subscriber, <see cref="HubLifetime.UpdateDevice"/> and revalidation). Each
    /// read takes a generation before it starts, and a result is installed only if no read that started later has
    /// already installed its own. Without that, a slow read of the old state could overwrite a newer pause or share
    /// removal until the next revalidation.
    /// </summary>
    private readonly Lock _stateLock = new();
    private static ulong _tokenReadGeneration;
    private ulong _tokenAppliedGeneration;
    private ulong _permissionsReadGeneration;
    private ulong _permissionsAppliedGeneration;

    /// <summary>
    /// The id the authenticating session is stored under, null when authenticated via an API token.
    /// </summary>
    public string? SessionId { get; private set; }

    /// <summary>
    /// The user controlling through this connection.
    /// </summary>
    public Guid UserId => _currentUser.Id;

    /// <summary>
    /// The owner of the hub this connection controls, once known.
    /// </summary>
    public Guid? DeviceOwnerId => _device?.OwnerId;

    /// <summary>
    /// ID of the connected hub
    /// </summary>
    public Guid? HubId { get; private set; }

    private Device? _device;
    /// <summary>
    /// Replaced as a whole, never changed in place, so frames read it without a lock. See <see cref="UpdatePermissions"/>.
    /// </summary>
    private FrozenDictionary<Guid, LiveShockerPermission> _sharedShockers = FrozenDictionary<Guid, LiveShockerPermission>.Empty;
    private byte _tps = 10;
    private long _pingTimestamp = Stopwatch.GetTimestamp();
    private ushort _latencyMs;
    private HubLifetime? _hubLifetime;

    private HubLifetime HubLifetime =>
        _hubLifetime ?? throw new InvalidOperationException("Hub lifetime is null but was accessed");

    /// <summary>
    /// Connection Id for this connection, unique and random per connection
    /// </summary>
    public Guid ConnectionId => Guid.CreateVersion7();

    private readonly Timer _pingTimer = new(PingInterval);

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="logger"></param>
    /// <param name="dbContextFactory"></param>
    /// <param name="tokenUpdateSubscriber"></param>
    /// <param name="revocationSubscriber"></param>
    /// <param name="scopeFactory"></param>
    /// <param name="revalidationOptions"></param>
    /// <param name="hubLifetimeManager"></param>
    /// <param name="metrics"></param>
    public LiveControlController(HubLifetimeManager hubLifetimeManager, IDbContextFactory<OpenShockContext> dbContextFactory, ApiTokenUpdateSubscriber tokenUpdateSubscriber, LiveControlRevocationSubscriber revocationSubscriber, IServiceScopeFactory scopeFactory, IOptions<HubRevalidationOptions> revalidationOptions, GatewayMetrics metrics, ILogger<LiveControlController> logger) : base(logger)
    {
        _hubLifetimeManager = hubLifetimeManager;
        _dbContextFactory = dbContextFactory;
        _tokenUpdateSubscriber = tokenUpdateSubscriber;
        _revocationSubscriber = revocationSubscriber;
        _scopeFactory = scopeFactory;
        _revalidationInterval = revalidationOptions.Value.Interval;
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
    /// Update all shockers permissions for this user on this hub
    /// </summary>
    /// <param name="db"></param>
    [NonAction]
    public async Task UpdatePermissions(OpenShockContext db)
    {
        Logger.LogDebug("Updating shared permissions for hub [{HubId}] for user [{User}]", Id,
            _currentUser.Id);

        var generation = Interlocked.Increment(ref _permissionsReadGeneration);
        var permissions = (await QueryPermissions(db)).ToFrozenDictionary();

        lock (_stateLock)
        {
            // A refresh that started after this one has already installed what it read.
            if (generation <= _permissionsAppliedGeneration) return;
            _permissionsAppliedGeneration = generation;
            _sharedShockers = permissions;
        }
    }

    private async Task<Dictionary<Guid, LiveShockerPermission>> QueryPermissions(OpenShockContext db)
    {
        if (_device!.OwnerId == _currentUser.Id)
        {
            Logger.LogTrace("User is owner of hub");
            return await db.Shockers.Where(x => x.DeviceId == Id && x.Device.Owner.UserDeactivation == null).ToDictionaryAsync(x => x.Id, x =>
                new LiveShockerPermission
                {
                    Paused = x.IsPaused,
                    PermsAndLimits = new SharePermsAndLimits
                    {
                        Shock = x.AllowShock,
                        Vibrate = x.AllowVibrate,
                        Sound = x.AllowSound,
                        Duration = x.MaxDuration,
                        Intensity = x.MaxIntensity,
                        Live = x.AllowLiveControl
                    }
                });
        }

        return await db.UserShares
            .Where(x => x.Shocker.DeviceId == Id && x.SharedWithUserId == _currentUser.Id && x.Shocker.Device.Owner.UserDeactivation == null)
            .Select(x => new
            {
                x.ShockerId,
                Lsp = new LiveShockerPermission
                {
                    Paused = x.Shocker.IsPaused || x.IsPaused,
                    PermsAndLimits = new SharePermsAndLimits
                    {
                        Sound = x.AllowSound && x.Shocker.AllowSound,
                        Vibrate = x.AllowVibrate && x.Shocker.AllowVibrate,
                        Shock = x.AllowShock && x.Shocker.AllowShock,
                        Duration = ControlLimitUtils.MinCap(x.MaxDuration, x.Shocker.MaxDuration),
                        Intensity = ControlLimitUtils.MinCap(x.MaxIntensity, x.Shocker.MaxIntensity),
                        Live = x.AllowLiveControl && x.Shocker.AllowLiveControl
                    }
                }
            }).ToDictionaryAsync(x => x.ShockerId, x => x.Lsp);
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

        await using (var db = await _dbContextFactory.CreateDbContextAsync())
        {
            var hubExistsAndYouHaveAccess = await db.Devices.AnyAsync(x =>
                x.Id == HubId && x.Owner.UserDeactivation == null && (x.OwnerId == _currentUser.Id || x.Shockers.Any(y =>
                    y.UserShares.Any(z => z.SharedWithUserId == _currentUser.Id && z.AllowLiveControl))));

            if (!hubExistsAndYouHaveAccess)
            {
                return WebsocketError.WebsocketLiveControlHubNotFound;
            }

            _device = await db.Devices.FirstOrDefaultAsync(x => x.Id == HubId);

            await UpdatePermissions(db);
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
            _tokenState = TokenState.From(apiToken);
        }
        else if (HttpContext.TryGetUserSessionToken(out var sessionToken))
        {
            _sessionToken = sessionToken;
            SessionId = HubConnectionTracker.GetSessionId(sessionToken);
        }
    }

    /// <summary>
    /// Take a generation for a read of an API token. Call before the database read whose result is passed to
    /// <see cref="ApplyToken"/>. Shared by all connections: a connection only compares generations with the last
    /// one it applied, so one increasing sequence serves them all, and one read can be applied to many connections.
    /// </summary>
    public static ulong BeginTokenRead() => Interlocked.Increment(ref _tokenReadGeneration);

    /// <summary>
    /// Apply the current state of the authenticating API token to this connection, pushed by the
    /// <see cref="ApiTokenUpdateSubscriber"/> when the token changed. The caller has checked it may still control.
    /// Ignored if a read that started later, per <paramref name="generation"/>, has already been applied.
    /// </summary>
    /// <param name="token"></param>
    /// <param name="generation">From <see cref="BeginTokenRead"/>, taken before <paramref name="token"/> was read.</param>
    [NonAction]
    public void ApplyToken(ApiToken token, ulong generation)
    {
        lock (_stateLock)
        {
            if (generation <= _tokenAppliedGeneration) return;
            _tokenAppliedGeneration = generation;
            _tokenState = TokenState.From(token);
        }
    }

    /// <summary>
    /// The session or token this connection authenticated with may no longer control: stop accepting frames and
    /// close the socket. Safe to call more than once and from any thread.
    /// </summary>
    [NonAction]
    public async Task Revoke()
    {
        if (Interlocked.Exchange(ref _revokedFlag, 1) != 0) return;

        Logger.LogInformation("Closing live control connection of user [{UserId}] for hub [{HubId}], its authentication is no longer valid",
            _currentUser.Id, HubId);

        try
        {
            await ForceClose(WebSocketCloseStatus.PolicyViolation, "Authentication is no longer valid");
        }
        catch (Exception e)
        {
            // The socket may already be closing on its own; the flag above stops all control either way.
            Logger.LogDebug(e, "Error while closing revoked live control connection");
        }
    }

    /// <summary>
    /// Re-check this connection against the database and the session store, for what the Redis messages cannot
    /// cover: a message that was lost, or a token that reached its expiry. Also refreshes the token's pause state
    /// and limits and the shared shocker permissions.
    /// </summary>
    private async Task Revalidate()
    {
        if (Revoked || Interlocked.Exchange(ref _revalidating, 1) == 1) return;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

            if (!await IsStillAuthenticated(scope.ServiceProvider, db))
            {
                await Revoke();
                return;
            }

            await UpdatePermissions(db);
            Interlocked.Exchange(ref _lastValidated, Stopwatch.GetTimestamp());
        }
        catch (OperationCanceledException) when (LinkedToken.IsCancellationRequested)
        {
            // Connection is closing anyway.
        }
        catch (Exception e)
        {
            // A transient failure must not drop a legitimate connection; the next ping retries.
            Logger.LogWarning(e, "Error while revalidating live control connection for hub [{HubId}]", HubId);
        }
        finally
        {
            Interlocked.Exchange(ref _revalidating, 0);
        }
    }

    private async Task<bool> IsStillAuthenticated(IServiceProvider services, OpenShockContext db)
    {
        if (!await IsCallerStillAuthenticated(services, db)) return false;

        // Someone controlling a shared hub loses it when the owner is deactivated. The owner's revocation message
        // closes those connections; this covers that message being lost.
        var ownerId = _device!.OwnerId;
        return ownerId == _currentUser.Id ||
               await db.Users.AnyAsync(u => u.Id == ownerId && u.UserDeactivation == null, LinkedToken);
    }

    private async Task<bool> IsCallerStillAuthenticated(IServiceProvider services, OpenShockContext db)
    {
        if (_tokenId is { } tokenId)
        {
            var generation = BeginTokenRead();
            var token = await db.ApiTokens
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == tokenId && x.User.UserDeactivation == null, LinkedToken);
            if (token is null || !token.CanControlShockers(DateTime.UtcNow)) return false;

            ApplyToken(token, generation);
            return true;
        }

        if (_sessionToken is null) return false;

        // Sessions are deleted on logout, on deactivation and on a password reset.
        var session = await services.GetRequiredService<ISessionService>().GetSessionByTokenAsync(_sessionToken);
        if (session is null || session.UserId != _currentUser.Id) return false;

        // That deletion happens after the database commit and can fail, so the account is the authority.
        return await db.Users.AnyAsync(u => u.Id == _currentUser.Id && u.ActivatedAt != null && u.UserDeactivation == null, LinkedToken);
    }

    private bool RevalidationDue()
    {
        var last = Interlocked.Read(ref _lastValidated);
        return last == 0 || Stopwatch.GetElapsedTime(last) >= _revalidationInterval;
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

        // When authenticated via an API token, register for live updates to its limits/pause state (or revocation)
        // so changes take effect on this connection without reconnecting.
        if (_tokenId is { } tokenId)
            await _tokenUpdateSubscriber.Register(this, tokenId);
        _revocationSubscriber.Register(this);

        // Authentication happened before the registrations above, so a revocation announced in between found
        // nothing to close. Look once now that announcements can reach this connection.
        await Revalidate();
        if (Revoked) return;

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
        // The socket is being closed because its authentication was revoked.
        if (Revoked) return;

        var tokenState = _tokenState;

        // An expired token may not control, even though nothing announces the expiry.
        if (tokenState is not null && tokenState.IsExpired(DateTime.UtcNow))
        {
            await Revoke();
            return;
        }

        // A paused API token may not send any control, mirroring the /shockers/control endpoint.
        if (tokenState is { Paused: true })
        {
            _metrics.Frame(GatewayMetrics.FrameOutcome.TokenPaused, frame.Type);
            await QueueMessage(new LiveControlResponse<LiveResponseType>
            {
                ResponseType = LiveResponseType.TokenPaused
            });

            return;
        }

        var permCheck = CheckFramePermissions(frame.Shocker, frame.Type);
        await (permCheck switch
        {
            SharePermsAndLimits perms => ForwardFrame(frame, perms, tokenState?.Limits),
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

    private Results.Union5<SharePermsAndLimits, Results.NotFound, LiveNotEnabled, NoPermission, ShockerPaused> CheckFramePermissions(Guid shocker, ControlType controlType)
    {
        if (!_sharedShockers.TryGetValue(shocker, out var shockerShare)) return new Results.NotFound();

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

        // Close an idle connection whose token expired, rather than waiting for its next frame.
        if (_tokenState is { } tokenState && tokenState.IsExpired(DateTime.UtcNow))
        {
            await Revoke();
            return;
        }

        if (RevalidationDue()) await Revalidate();
        if (Revoked) return;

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

        _revocationSubscriber.Unregister(this);

        if (_tokenId is { } tokenId)
        {
            try
            {
                await _tokenUpdateSubscriber.Unregister(this, tokenId);
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "Error unregistering from api token updates");
            }
        }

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
