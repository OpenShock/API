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
/// Hub changes are not handled here: a gateway already listens on each connected hub's own channel and signals
/// from there, and no other service holds connections that depend on a hub.
/// </remarks>
public sealed class AuthorityChangeSubscriber : IHostedService
{
    private static readonly string LoginSessionKeyPrefix = typeof(LoginSession).FullName + ":";

    private readonly ISubscriber _subscriber;
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<AuthorityChangeSubscriber> _logger;

    public AuthorityChangeSubscriber(IConnectionMultiplexer connectionMultiplexer, ConnectionAuthorityRegistry registry, ILogger<AuthorityChangeSubscriber> logger)
    {
        _subscriber = connectionMultiplexer.GetSubscriber();
        _registry = registry;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _subscriber.SubscribeAsync(RedisChannels.AuthorityChanged, HandleAuthorityChanged);
        await _subscriber.SubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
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
}
