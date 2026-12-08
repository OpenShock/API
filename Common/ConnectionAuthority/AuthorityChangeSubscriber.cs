using OpenShock.Common.Redis;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The background service that decides when to read the <see cref="IAuthorityChangeLog"/>. It runs in every
/// service that holds long-lived connections (API and gateway).
/// </summary>
/// <remarks>
/// <para>The log is read through <see cref="AuthorityChangeReader"/> in three situations:</para>
/// <list type="bullet">
/// <item>A message arrives on <see cref="RedisChannels.AuthorityChanged"/>, meaning an entry was just added.</item>
/// <item>The Redis connection is restored.</item>
/// <item>Every <see cref="ConnectionAuthorityOptions.CatchUpInterval"/>, in case that message was lost.</item>
/// </list>
/// <para>
/// Session expiry is the one change that never enters the log. Redis reports it with a key-expired event, which
/// is lost if this instance is disconnected at that moment. So when the subscription connection is restored,
/// every connection that depends on a session is checked.
/// </para>
/// </remarks>
public sealed class AuthorityChangeSubscriber : BackgroundService
{
    private static readonly string LoginSessionKeyPrefix = typeof(LoginSession).FullName + ":";

    private readonly IConnectionMultiplexer _connectionMultiplexer;
    private readonly ISubscriber _subscriber;
    private readonly AuthorityChangeReader _reader;
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<AuthorityChangeSubscriber> _logger;

    /// <summary>
    /// Released to make the loop read the log now. It holds at most one release, so several wake-ups before the
    /// next read result in a single read.
    /// </summary>
    private readonly SemaphoreSlim _wake = new(0, 1);

    public AuthorityChangeSubscriber(IConnectionMultiplexer connectionMultiplexer, AuthorityChangeReader reader, ConnectionAuthorityRegistry registry, ILogger<AuthorityChangeSubscriber> logger)
    {
        _connectionMultiplexer = connectionMultiplexer;
        _subscriber = connectionMultiplexer.GetSubscriber();
        _reader = reader;
        _registry = registry;
        _logger = logger;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Write the starting marker first, before the service accepts connections. See AuthorityChangeReader.StartAsync.
        await _reader.StartAsync();

        await _subscriber.SubscribeAsync(RedisChannels.AuthorityChanged, HandleAuthorityChanged);
        await _subscriber.SubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
        _connectionMultiplexer.ConnectionRestored += HandleConnectionRestored;

        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _connectionMultiplexer.ConnectionRestored -= HandleConnectionRestored;
        await _subscriber.UnsubscribeAsync(RedisChannels.AuthorityChanged, HandleAuthorityChanged);
        await _subscriber.UnsubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);

        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _registry.CatchUpInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(interval, stoppingToken);
                await _reader.CatchUpAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The service is shutting down.
            }
            catch (Exception e)
            {
                // Redis could not be reached. The next read continues from the same position.
                _logger.LogWarning(e, "Failed to read the authority change log");
            }
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A read is already pending.
        }
    }

    private void HandleAuthorityChanged(RedisChannel _, RedisValue __) => Wake();

    private void HandleKeyExpired(RedisChannel _, RedisValue message)
    {
        // A session key expired in Redis. For the connections using that session, this is the same as deleting it.
        var key = (string?)message;
        if (key is null || !key.StartsWith(LoginSessionKeyPrefix, StringComparison.Ordinal)) return;

        _registry.Signal(AuthorityChange.Session(key[LoginSessionKeyPrefix.Length..]));
    }

    private void HandleConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        Wake();

        if (e.ConnectionType != ConnectionType.Subscription) return;

        _logger.LogInformation("Redis subscription connection restored, checking the connections that depend on a session for an expiry missed meanwhile");
        _registry.SignalWhere(DependsOnASession);
    }

    private static bool DependsOnASession(ConnectionSubject subject) =>
        subject is SignalRSubject { Credential: SessionCredential } or LiveControlSubject { Credential: SessionCredential };

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
