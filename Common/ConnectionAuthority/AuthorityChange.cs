using MessagePack;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// A notice that something connections depend on has changed: a user, session, API token, hub or public share.
/// It carries only the id of what changed, never the new state. Affected connections read their new grant from
/// the database, so changes that arrive late or out of order cannot leave a connection with wrong permissions.
/// </summary>
/// <remarks>
/// Serialized with MessagePack and stored in the change log (see <see cref="IAuthorityChangeLog"/>). The union
/// keys are part of the wire format: give new cases new keys and never change the existing ones.
/// </remarks>
[Union(0, typeof(UserChanged))]
[Union(1, typeof(SessionChanged))]
[Union(2, typeof(ApiTokenChanged))]
[Union(3, typeof(DeviceChanged))]
[Union(4, typeof(PublicShareChanged))]
public closed record AuthorityChange
{
    public static AuthorityChange User(Guid userId) => new UserChanged(userId);

    /// <param name="sessionId">The id the session is stored under in Redis, see <see cref="SessionIds.FromToken"/>.</param>
    public static AuthorityChange Session(string sessionId) => new SessionChanged(sessionId);

    public static AuthorityChange ApiToken(Guid tokenId) => new ApiTokenChanged(tokenId);
    public static AuthorityChange Device(Guid deviceId) => new DeviceChanged(deviceId);
    public static AuthorityChange UserShare(Guid deviceId, Guid recipientId) =>
        new DeviceChanged(deviceId) { RecipientId = recipientId };
    public static AuthorityChange PublicShare(Guid publicShareId) => new PublicShareChanged(publicShareId);
}

/// <summary>An account was deactivated or deleted, or can no longer be used for another reason.</summary>
[MessagePackObject]
public sealed record UserChanged([property: Key(0)] Guid UserId) : AuthorityChange;

/// <summary>A login session was deleted or expired.</summary>
/// <param name="SessionId">The id the session is stored under in Redis.</param>
[MessagePackObject]
public sealed record SessionChanged([property: Key(0)] string SessionId) : AuthorityChange
{
    /// <summary>Overridden so the session id is never written to a log.</summary>
    public override string ToString() => nameof(SessionChanged);
}

/// <summary>An API token was edited, paused or deleted.</summary>
[MessagePackObject]
public sealed record ApiTokenChanged([property: Key(0)] Guid TokenId) : AuthorityChange;

/// <summary>A hub was deleted or got a new token, or its shockers or the shares on them changed.</summary>
[MessagePackObject]
public sealed record DeviceChanged([property: Key(0)] Guid DeviceId) : AuthorityChange
{
    // Older readers ignore the extra key and safely refresh the whole device.
    [Key(1)] public Guid? RecipientId { get; init; }
}

/// <summary>A public share was edited or deleted, or its password was set or changed.</summary>
[MessagePackObject]
public sealed record PublicShareChanged([property: Key(0)] Guid PublicShareId) : AuthorityChange;
