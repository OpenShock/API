using OpenShock.Common.Redis;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Keeps this instance's connections up with what is announced about changes in authority. The same in every
/// service that holds long-lived connections.
/// </summary>
/// <remarks>
/// The changes themselves are in the <see cref="IAuthorityChangeLog"/>, where they wait for an instance that was
/// not listening. This decides when to read it: at once when <see cref="RedisChannels.AuthorityChanged"/> says
/// there is something new, when the Redis connection comes back, and every
/// <see cref="ConnectionAuthorityOptions.CatchUpInterval"/> in case that message was lost.
/// <para>
/// A session that reaches its lifetime is only ever announced by a Redis expiry event, which is lost when nobody
/// is listening. So when the connection that carries them comes back, the connections that depend on a session
/// are checked.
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

    /// <summary>Released when there may be something new to read. One pending release is enough for any number of reasons.</summary>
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
        // Before anything else, and before the service takes connections: reading starts from here.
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
                // Shutting down.
            }
            catch (Exception e)
            {
                // Redis trouble. Reading carries on from the same place at the next reason to.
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
            // Already asked to read.
        }
    }

    private void HandleAuthorityChanged(RedisChannel _, RedisValue __) => Wake();

    private void HandleKeyExpired(RedisChannel _, RedisValue message)
    {
        // A session that reached its lifetime: the same as a deleted one for the connections using it.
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
