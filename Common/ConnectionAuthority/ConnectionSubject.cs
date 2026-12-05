namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Everything an open connection's authority depends on, by what kind of connection it is. A change to any of
/// the things named here is a reason to check the connection again, see <see cref="AuthorityChange"/>.
/// </summary>
public closed record ConnectionSubject
{
    /// <summary>Whether a change to the thing named by <paramref name="change"/> can affect this connection.</summary>
    public abstract bool IsAffectedBy(AuthorityChange change);

    /// <summary>The connection in words for a log, without the credentials it holds.</summary>
    protected abstract string Describe();

    /// <summary>
    /// Sealed, so no case gets a generated one that would put a session or hub token into a log.
    /// </summary>
    public sealed override string ToString() => Describe();
}

/// <summary>
/// A SignalR hub connection: someone signed in, a guest on a public share, or someone signed in on a public share.
/// </summary>
/// <param name="Credential">What the connection authenticated with, null for a guest.</param>
/// <param name="PublicShare">The public share the connection controls, if it is on one.</param>
public sealed record SignalRSubject(ConnectionCredential? Credential, PublicShareAccess? PublicShare = null) : ConnectionSubject
{
    public override bool IsAffectedBy(AuthorityChange change) =>
        Credential?.IsAffectedBy(change) == true || PublicShare?.IsAffectedBy(change) == true;

    protected override string Describe() => (Credential, PublicShare) switch
    {
        (not null, not null) => $"SignalR connection ({Credential}, {PublicShare})",
        (not null, null) => $"SignalR connection ({Credential})",
        (null, not null) => $"SignalR connection (guest, {PublicShare})",
        (null, null) => "SignalR connection (anonymous)"
    };
}

/// <summary>A live control socket on a gateway. Needs shockers.use and the shockers it may control.</summary>
/// <param name="Credential">What the connection authenticated with. Live control is never anonymous.</param>
/// <param name="DeviceId">The hub the socket controls.</param>
/// <param name="DeviceOwnerId">The owner of <paramref name="DeviceId"/>.</param>
public sealed record LiveControlSubject(ConnectionCredential Credential, Guid DeviceId, Guid DeviceOwnerId) : ConnectionSubject
{
    public override bool IsAffectedBy(AuthorityChange change) => change.Kind switch
    {
        AuthorityChangeKind.Device => change.Id == DeviceId,
        AuthorityChangeKind.User => change.Id == DeviceOwnerId || Credential.IsAffectedBy(change),
        _ => Credential.IsAffectedBy(change)
    };

    protected override string Describe() => $"live control connection ({Credential}, hub [{DeviceId}])";
}

/// <summary>The socket of a hub (the device itself) on a gateway.</summary>
/// <param name="DeviceId">The hub the socket belongs to.</param>
/// <param name="DeviceOwnerId">The owner of <paramref name="DeviceId"/>.</param>
/// <param name="HubToken">The token the hub authenticated with.</param>
public sealed record HubSocketSubject(Guid DeviceId, Guid DeviceOwnerId, string HubToken) : ConnectionSubject
{
    public override bool IsAffectedBy(AuthorityChange change) => change.Kind switch
    {
        AuthorityChangeKind.Device => change.Id == DeviceId,
        AuthorityChangeKind.User => change.Id == DeviceOwnerId,
        _ => false
    };

    protected override string Describe() => $"hub socket (hub [{DeviceId}])";
}

/// <summary>What a connection authenticated with.</summary>
/// <param name="UserId">The user the connection acts as.</param>
public closed record ConnectionCredential(Guid UserId)
{
    public bool IsAffectedBy(AuthorityChange change) => change.Kind switch
    {
        AuthorityChangeKind.User => change.Id == UserId,
        AuthorityChangeKind.Session => this is SessionCredential session && session.SessionId == change.SessionId,
        AuthorityChangeKind.ApiToken => this is ApiTokenCredential token && token.TokenId == change.Id,
        _ => false
    };
}

/// <param name="UserId">The user the session belongs to.</param>
/// <param name="SessionToken">The session token the connection authenticated with.</param>
public sealed record SessionCredential(Guid UserId, string SessionToken) : ConnectionCredential(UserId)
{
    /// <summary>The id the session is stored under, which is what a session change names.</summary>
    public string SessionId { get; } = SessionIds.FromToken(SessionToken);

    /// <summary>Written out by hand to keep the session token and the id derived from it out of a log.</summary>
    public override string ToString() => $"session of user [{UserId}]";
}

/// <param name="UserId">The user the token belongs to.</param>
/// <param name="TokenId">The API token the connection authenticated with.</param>
public sealed record ApiTokenCredential(Guid UserId, Guid TokenId) : ConnectionCredential(UserId)
{
    public override string ToString() => $"API token [{TokenId}] of user [{UserId}]";
}

/// <summary>A public share as a connection got onto it.</summary>
/// <param name="PublicShareId">The public share the connection controls.</param>
/// <param name="OwnerId">The share's owner, whose deactivation ends the connection too.</param>
/// <param name="PasswordStamp">The share's password stamp when the connection was let in, null when it had no password.</param>
public sealed record PublicShareAccess(Guid PublicShareId, Guid OwnerId, Guid? PasswordStamp)
{
    public bool IsAffectedBy(AuthorityChange change) => change.Kind switch
    {
        AuthorityChangeKind.PublicShare => change.Id == PublicShareId,
        AuthorityChangeKind.User => change.Id == OwnerId,
        _ => false
    };

    public override string ToString() => $"public share [{PublicShareId}]";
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
