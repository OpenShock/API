using StackExchange.Redis;

namespace OpenShock.Common.Services.RedisPubSub;

public static class RedisChannels
{
    public static readonly RedisChannel KeyEventExpired = new("__keyevent@0__:expired", RedisChannel.PatternMode.Literal); 
   
    public static RedisChannel DeviceMessage(Guid deviceId) => new($"device-msg:{deviceId}", RedisChannel.PatternMode.Literal);

    public static readonly RedisChannel DeviceStatus = new("device-status", RedisChannel.PatternMode.Literal);

    /// <summary>
    /// A wake-up for the instances that hold long-lived connections: a new entry was added to the
    /// <see cref="OpenShock.Common.ConnectionAuthority.IAuthorityChangeLog"/>, read it now. The message has no
    /// payload. An instance that misses it reads the log a few seconds later on a timer.
    /// </summary>
    /// <remarks>
    /// Authority changes are announced only through that log. The per-hub <see cref="DeviceMessage"/> channel is
    /// separate: it carries commands for the hub itself, such as reloading its shockers, and has nothing to do with
    /// who may use the hub.
    /// </remarks>
    public static readonly RedisChannel AuthorityChanged = new("authority-changed", RedisChannel.PatternMode.Literal);

    /// <summary>
    /// Fired when a row is added to the email outbox, so the email consumer drains it immediately
    /// instead of waiting for its next poll. Payload-less: it is purely a "wake up and check" nudge.
    /// </summary>
    public static readonly RedisChannel EmailOutboxPending = new("email-outbox-pending", RedisChannel.PatternMode.Literal);
}
