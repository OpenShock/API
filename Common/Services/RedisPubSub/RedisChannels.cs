using StackExchange.Redis;

namespace OpenShock.Common.Services.RedisPubSub;

public static class RedisChannels
{
    public static readonly RedisChannel KeyEventExpired = new("__keyevent@0__:expired", RedisChannel.PatternMode.Literal); 
   
    public static RedisChannel DeviceMessage(Guid deviceId) => new($"device-msg:{deviceId}", RedisChannel.PatternMode.Literal);

    public static readonly RedisChannel DeviceStatus = new("device-status", RedisChannel.PatternMode.Literal);

    /// <summary>
    /// Fired when something an open connection's authority can depend on changed: an account, a login session, an
    /// API token, a hub or a public share. The payload is an <see cref="OpenShock.Common.Redis.PubSub.AuthorityChangedMessage"/>
    /// naming what changed. Every instance holding long-lived connections listens and has the affected ones look
    /// up what they may do now.
    /// </summary>
    /// <remarks>
    /// This is the only way a change in authority is announced. A hub's own <see cref="DeviceMessage"/> channel
    /// carries what the hub itself is told to do, including to reload its shockers, and says nothing about who may
    /// use it.
    /// </remarks>
    public static readonly RedisChannel AuthorityChanged = new("authority-changed", RedisChannel.PatternMode.Literal);

    /// <summary>
    /// Fired when a row is added to the email outbox, so the email consumer drains it immediately
    /// instead of waiting for its next poll. Payload-less: it is purely a "wake up and check" nudge.
    /// </summary>
    public static readonly RedisChannel EmailOutboxPending = new("email-outbox-pending", RedisChannel.PatternMode.Literal);
}
