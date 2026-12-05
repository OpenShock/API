using System.Collections.Concurrent;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Utils;
using OpenShock.LiveControlGateway.Controllers;
using StackExchange.Redis;

namespace OpenShock.LiveControlGateway.PubSub;

/// <summary>
/// The live control connections open on this gateway, closed when the session or account they belong to is
/// revoked. A live control socket is authenticated once, when it opens, so without this a logged out session or
/// a deactivated account could keep controlling through a socket opened before.
/// </summary>
/// <remarks>
/// API token changes are handled per token by <see cref="ApiTokenUpdateSubscriber"/>. A lost message is covered
/// by each connection re-checking itself against the database at a bounded interval.
/// </remarks>
public sealed class LiveControlRevocationSubscriber : IHostedService
{
    private readonly ISubscriber _subscriber;
    private readonly ILogger<LiveControlRevocationSubscriber> _logger;
    private readonly ConcurrentDictionary<LiveControlController, byte> _connections = new();

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="connectionMultiplexer"></param>
    /// <param name="logger"></param>
    public LiveControlRevocationSubscriber(IConnectionMultiplexer connectionMultiplexer, ILogger<LiveControlRevocationSubscriber> logger)
    {
        _subscriber = connectionMultiplexer.GetSubscriber();
        _logger = logger;
    }

    /// <summary>Start closing this connection when its session or account is revoked.</summary>
    public void Register(LiveControlController connection) => _connections.TryAdd(connection, 0);

    /// <summary>Stop tracking this connection.</summary>
    public void Unregister(LiveControlController connection) => _connections.TryRemove(connection, out _);

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _subscriber.SubscribeAsync(RedisChannels.SessionRevoked, HandleSessionRevoked);
        await _subscriber.SubscribeAsync(RedisChannels.UserAuthRevoked, HandleUserAuthRevoked);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _subscriber.UnsubscribeAsync(RedisChannels.SessionRevoked, HandleSessionRevoked);
        await _subscriber.UnsubscribeAsync(RedisChannels.UserAuthRevoked, HandleUserAuthRevoked);
    }

    private void HandleSessionRevoked(RedisChannel _, RedisValue message)
    {
        var sessionId = (string?)message;
        if (string.IsNullOrEmpty(sessionId)) return;

        Revoke(c => c.SessionId == sessionId, "session revoked");
    }

    private void HandleUserAuthRevoked(RedisChannel _, RedisValue message)
    {
        if (!Guid.TryParse((string?)message, out var userId)) return;

        // The user's own connections, and everyone controlling a hub they own through a share.
        Revoke(c => c.UserId == userId || c.DeviceOwnerId == userId, "account revoked");
    }

    private void Revoke(Func<LiveControlController, bool> predicate, string reason)
    {
        var closed = 0;
        foreach (var connection in _connections.Keys)
        {
            if (!predicate(connection)) continue;

            _connections.TryRemove(connection, out _);
            OsTask.Run(connection.Revoke);
            closed++;
        }

        if (closed > 0) _logger.LogDebug("Closing {Count} live control connection(s): {Reason}", closed, reason);
    }
}
