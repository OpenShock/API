using MessagePack;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Something a connection's authority can depend on has changed. Names what changed and nothing more, on
/// purpose: the affected connections look up what they may do now, so a change cannot be applied out of order or
/// half-described.
/// </summary>
/// <remarks>
/// Travels over Redis between services as it is, see
/// <see cref="OpenShock.Common.Services.RedisPubSub.RedisChannels.AuthorityChanged"/>. The union keys are the wire
/// format: add new cases with new keys and leave the existing ones alone.
/// </remarks>
[Union(0, typeof(UserChanged))]
[Union(1, typeof(SessionChanged))]
[Union(2, typeof(ApiTokenChanged))]
[Union(3, typeof(DeviceChanged))]
[Union(4, typeof(PublicShareChanged))]
public closed record AuthorityChange
{
    public static AuthorityChange User(Guid userId) => new UserChanged(userId);

    /// <param name="sessionId">The id the session is stored under, see <see cref="SessionIds.FromToken"/>.</param>
    public static AuthorityChange Session(string sessionId) => new SessionChanged(sessionId);

    public static AuthorityChange ApiToken(Guid tokenId) => new ApiTokenChanged(tokenId);
    public static AuthorityChange Device(Guid deviceId) => new DeviceChanged(deviceId);
    public static AuthorityChange PublicShare(Guid publicShareId) => new PublicShareChanged(publicShareId);
}

/// <summary>An account was deactivated, deleted or otherwise may no longer be used.</summary>
[MessagePackObject]
public sealed record UserChanged([property: Key(0)] Guid UserId) : AuthorityChange;

/// <summary>A login session was deleted or expired.</summary>
/// <param name="SessionId">The id the session is stored under.</param>
[MessagePackObject]
public sealed record SessionChanged([property: Key(0)] string SessionId) : AuthorityChange
{
    /// <summary>Written out by hand to keep the session's id out of a log.</summary>
    public override string ToString() => nameof(SessionChanged);
}

/// <summary>An API token was edited, paused or deleted.</summary>
[MessagePackObject]
public sealed record ApiTokenChanged([property: Key(0)] Guid TokenId) : AuthorityChange;

/// <summary>A hub was deleted or got a new token, or its shockers or the shares on them changed.</summary>
[MessagePackObject]
public sealed record DeviceChanged([property: Key(0)] Guid DeviceId) : AuthorityChange;

/// <summary>Who may use a public share changed.</summary>
[MessagePackObject]
public sealed record PublicShareChanged([property: Key(0)] Guid PublicShareId) : AuthorityChange;
