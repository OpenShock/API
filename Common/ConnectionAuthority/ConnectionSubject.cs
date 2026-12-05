namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// What kind of long-lived connection this is, which decides what it needs to keep going.
/// </summary>
public enum ConnectionKind
{
    /// <summary>A SignalR hub connection.</summary>
    SignalR,

    /// <summary>A live control socket on a gateway. Needs shockers.use and the shockers it may control.</summary>
    LiveControl,

    /// <summary>The socket of a hub (the device itself) on a gateway.</summary>
    HubSocket
}

/// <summary>
/// Everything an open connection's authority depends on. A change to any of the things named here is a reason to
/// look at the connection again, see <see cref="AuthorityChange"/>.
/// </summary>
public sealed record ConnectionSubject
{
    public required ConnectionKind Kind { get; init; }

    /// <summary>The user the connection acts as, null for a guest or a hub socket.</summary>
    public Guid? UserId { get; init; }

    /// <summary>The session token the connection authenticated with, if it used a session.</summary>
    public string? SessionToken
    {
        get;
        init
        {
            field = value;
            SessionId = value is null ? null : SessionIds.FromToken(value);
        }
    }

    /// <summary>The id the session of <see cref="SessionToken"/> is stored under, which is what a session change names.</summary>
    public string? SessionId { get; private init; }

    /// <summary>The API token the connection authenticated with, if it used one.</summary>
    public Guid? ApiTokenId { get; init; }

    /// <summary>The hub a live control socket controls, or the hub a hub socket belongs to.</summary>
    public Guid? DeviceId { get; init; }

    /// <summary>The owner of <see cref="DeviceId"/>.</summary>
    public Guid? DeviceOwnerId { get; init; }

    /// <summary>The token a hub socket authenticated with.</summary>
    public string? HubToken { get; init; }

    /// <summary>The public share the connection controls.</summary>
    public Guid? PublicShareId { get; init; }

    /// <summary>The owner of <see cref="PublicShareId"/>.</summary>
    public Guid? PublicShareOwnerId { get; init; }

    /// <summary>The share's password stamp when the connection was let in, null when it had no password.</summary>
    public Guid? PublicSharePasswordStamp { get; init; }

    /// <summary>Whether a change to the thing named by <paramref name="change"/> can affect this connection.</summary>
    public bool IsAffectedBy(AuthorityChange change) => change.Kind switch
    {
        AuthorityChangeKind.Session => SessionId is not null && SessionId == change.SessionId,
        AuthorityChangeKind.User => UserId == change.Id || DeviceOwnerId == change.Id || PublicShareOwnerId == change.Id,
        AuthorityChangeKind.ApiToken => ApiTokenId == change.Id,
        AuthorityChangeKind.Device => DeviceId == change.Id,
        AuthorityChangeKind.PublicShare => PublicShareId == change.Id,
        _ => false
    };

    /// <summary>
    /// Written out by hand so the generated one cannot put <see cref="SessionToken"/> or <see cref="HubToken"/>, which
    /// are credentials, into a log.
    /// </summary>
    public override string ToString() =>
        $"{Kind} connection (user [{UserId}], API token [{ApiTokenId}], hub [{DeviceId}], public share [{PublicShareId}])";
}

/// <summary>The values travel over Redis between services, see <see cref="OpenShock.Common.Redis.PubSub.AuthorityChangedMessage"/>.</summary>
public enum AuthorityChangeKind : byte
{
    /// <summary>An account was deactivated, deleted or otherwise may no longer be used.</summary>
    User = 0,

    /// <summary>A login session was deleted or expired. Identified by <see cref="AuthorityChange.SessionId"/>.</summary>
    Session = 1,

    /// <summary>An API token was edited, paused or deleted.</summary>
    ApiToken = 2,

    /// <summary>A hub was deleted or got a new token, or its shockers or the shares on them changed.</summary>
    Device = 3,

    /// <summary>Who may use a public share changed.</summary>
    PublicShare = 4
}

/// <summary>
/// Something a connection's authority can depend on has changed. Carries no detail on purpose: the affected
/// connections look up what they may do now, so a change cannot be applied out of order or half-described.
/// </summary>
public readonly record struct AuthorityChange(AuthorityChangeKind Kind, Guid Id, string? SessionId = null)
{
    public static AuthorityChange User(Guid userId) => new(AuthorityChangeKind.User, userId);
    public static AuthorityChange ApiToken(Guid tokenId) => new(AuthorityChangeKind.ApiToken, tokenId);
    public static AuthorityChange Device(Guid deviceId) => new(AuthorityChangeKind.Device, deviceId);
    public static AuthorityChange PublicShare(Guid publicShareId) => new(AuthorityChangeKind.PublicShare, publicShareId);

    /// <param name="sessionId">The id the session is stored under, see <see cref="SessionIds.FromToken"/>.</param>
    public static AuthorityChange Session(string sessionId) => new(AuthorityChangeKind.Session, Guid.Empty, sessionId);
}
