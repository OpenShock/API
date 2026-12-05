using MessagePack;
using OpenShock.Common.Redis;
using OpenShock.Common.Redis.PubSub;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Turns what Redis says about changes in someone's authority into signals for the
/// <see cref="ConnectionAuthorityRegistry"/>. The same in every service that holds long-lived connections.
/// </summary>
/// <remarks>
/// Redis pub/sub delivers a message only to who is listening at that moment. While this instance's Redis
/// connection is down it hears nothing, so when the connection comes back every connection is treated as if a
/// change had been announced for it. That leaves the periodic check to cover only a message lost on a healthy
/// connection.
/// <para>
/// Hub changes are not handled here: a gateway already listens on each connected hub's own channel and signals
/// from there, and no other service holds connections that depend on a hub.
/// </para>
/// </remarks>
public sealed class AuthorityChangeSubscriber : IHostedService
{
    private static readonly string LoginSessionKeyPrefix = typeof(LoginSession).FullName + ":";

    private readonly IConnectionMultiplexer _connectionMultiplexer;
    private readonly ISubscriber _subscriber;
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<AuthorityChangeSubscriber> _logger;

    public AuthorityChangeSubscriber(IConnectionMultiplexer connectionMultiplexer, ConnectionAuthorityRegistry registry, ILogger<AuthorityChangeSubscriber> logger)
    {
        _connectionMultiplexer = connectionMultiplexer;
        _subscriber = connectionMultiplexer.GetSubscriber();
        _registry = registry;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _subscriber.SubscribeAsync(RedisChannels.AuthorityChanged, HandleAuthorityChanged);
        await _subscriber.SubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
        _connectionMultiplexer.ConnectionRestored += HandleConnectionRestored;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _connectionMultiplexer.ConnectionRestored -= HandleConnectionRestored;
        await _subscriber.UnsubscribeAsync(RedisChannels.AuthorityChanged, HandleAuthorityChanged);
        await _subscriber.UnsubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
    }

    private void HandleAuthorityChanged(RedisChannel _, RedisValue message)
    {
        if (!message.HasValue) return;

        AuthorityChangedMessage change;
        try
        {
            change = MessagePackSerializer.Deserialize<AuthorityChangedMessage>((ReadOnlyMemory<byte>)message);
        }
        catch (Exception e)
        {
            // What changed is unknown, so anything may have.
            _logger.LogError(e, "Failed to read an authority change, checking every connection");
            _registry.SignalAll();
            return;
        }

        _registry.Signal(change.ToChange());
    }

    private void HandleKeyExpired(RedisChannel _, RedisValue message)
    {
        // A session that reached its lifetime: the same as a deleted one for the connections using it.
        var key = (string?)message;
        if (key is null || !key.StartsWith(LoginSessionKeyPrefix, StringComparison.Ordinal)) return;

        _registry.Signal(AuthorityChange.Session(key[LoginSessionKeyPrefix.Length..]));
    }

    private void HandleConnectionRestored(object? sender, ConnectionFailedEventArgs e)
    {
        // Only the connection that carries the subscriptions matters: messages published while it was down are gone.
        if (e.ConnectionType != ConnectionType.Subscription) return;

        _logger.LogInformation("Redis subscription connection restored, checking {Count} open connection(s) for changes missed meanwhile", _registry.Count);
        _registry.SignalAll();
    }
}
