using OpenShock.Common.Redis;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Turns the Redis messages that announce a change in someone's authority into
/// <see cref="ConnectionAuthorityRegistry.Signal"/>. The same in every service that holds long-lived connections.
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

    public AuthorityChangeSubscriber(IConnectionMultiplexer connectionMultiplexer, ConnectionAuthorityRegistry registry)
    {
        _subscriber = connectionMultiplexer.GetSubscriber();
        _registry = registry;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _subscriber.SubscribeAsync(RedisChannels.SessionRevoked, HandleSessionRevoked);
        await _subscriber.SubscribeAsync(RedisChannels.UserAuthRevoked, HandleUserAuthRevoked);
        await _subscriber.SubscribeAsync(RedisChannels.ApiTokenUpdateAll, HandleApiTokenUpdate);
        await _subscriber.SubscribeAsync(RedisChannels.PublicShareAccessRevoked, HandlePublicShareAccessRevoked);
        await _subscriber.SubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _subscriber.UnsubscribeAsync(RedisChannels.SessionRevoked, HandleSessionRevoked);
        await _subscriber.UnsubscribeAsync(RedisChannels.UserAuthRevoked, HandleUserAuthRevoked);
        await _subscriber.UnsubscribeAsync(RedisChannels.ApiTokenUpdateAll, HandleApiTokenUpdate);
        await _subscriber.UnsubscribeAsync(RedisChannels.PublicShareAccessRevoked, HandlePublicShareAccessRevoked);
        await _subscriber.UnsubscribeAsync(RedisChannels.KeyEventExpired, HandleKeyExpired);
    }

    private void HandleSessionRevoked(RedisChannel _, RedisValue message)
    {
        var sessionId = (string?)message;
        if (!string.IsNullOrEmpty(sessionId)) _registry.SignalSession(sessionId);
    }

    private void HandleUserAuthRevoked(RedisChannel _, RedisValue message)
    {
        if (Guid.TryParse((string?)message, out var userId))
            _registry.Signal(new AuthorityChange(AuthorityChangeKind.User, userId));
    }

    private void HandlePublicShareAccessRevoked(RedisChannel _, RedisValue message)
    {
        if (Guid.TryParse((string?)message, out var publicShareId))
            _registry.Signal(new AuthorityChange(AuthorityChangeKind.PublicShare, publicShareId));
    }

    private void HandleApiTokenUpdate(RedisChannel channel, RedisValue _)
    {
        var channelName = (string?)channel;
        if (channelName is null || !channelName.StartsWith(RedisChannels.ApiTokenUpdatePrefix, StringComparison.Ordinal)) return;
        if (!Guid.TryParse(channelName.AsSpan(RedisChannels.ApiTokenUpdatePrefix.Length), out var tokenId)) return;

        _registry.Signal(new AuthorityChange(AuthorityChangeKind.ApiToken, tokenId));
    }

    private void HandleKeyExpired(RedisChannel _, RedisValue message)
    {
        // A session that reached its lifetime: the same as a deleted one for the connections using it.
        var key = (string?)message;
        if (key is null || !key.StartsWith(LoginSessionKeyPrefix, StringComparison.Ordinal)) return;

        _registry.SignalSession(key[LoginSessionKeyPrefix.Length..]);
    }
}
