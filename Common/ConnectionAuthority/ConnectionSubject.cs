namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// What an open connection depends on: the credential it authenticated with and the hub or public share it
/// uses. There is one subclass per kind of connection. A change to anything named here makes the connection's
/// grant stale, see <see cref="AuthorityChange"/>.
/// </summary>
public closed record ConnectionSubject
{
    /// <summary>True when <paramref name="change"/> is about something this connection depends on.</summary>
    public abstract bool IsAffectedBy(AuthorityChange change);

    /// <summary>A description of the connection for log messages. It must not contain credentials.</summary>
    protected abstract string Describe();

    /// <summary>
    /// Sealed so that subclasses cannot get a compiler-generated ToString, which would write session and hub tokens
    /// to the log.
    /// </summary>
    public sealed override string ToString() => Describe();
}

/// <summary>
/// A SignalR hub connection. It can be a signed-in user, a guest on a public share, or a signed-in user on a
/// public share.
/// </summary>
/// <param name="Credential">What the connection authenticated with. Null for a guest.</param>
/// <param name="PublicShare">The public share the connection controls. Null when it is not on one.</param>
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

/// <summary>
/// A live control WebSocket on a gateway. Its grant requires the shockers.use permission and lists the shockers
/// it may control.
/// </summary>
/// <param name="Credential">What the connection authenticated with. Live control is never anonymous.</param>
/// <param name="DeviceId">The hub the socket controls.</param>
/// <param name="DeviceOwnerId">The owner of <paramref name="DeviceId"/>.</param>
public sealed record LiveControlSubject(ConnectionCredential Credential, Guid DeviceId, Guid DeviceOwnerId) : ConnectionSubject
{
    public override bool IsAffectedBy(AuthorityChange change) => change switch
    {
        DeviceChanged device => device.DeviceId == DeviceId &&
                                (device.RecipientId is null || device.RecipientId == Credential.UserId),
        UserChanged user => user.UserId == DeviceOwnerId || Credential.IsAffectedBy(change),
        _ => Credential.IsAffectedBy(change)
    };

    protected override string Describe() => $"live control connection ({Credential}, hub [{DeviceId}])";
}

/// <summary>The WebSocket of a hub (the physical device) on a gateway.</summary>
/// <param name="DeviceId">The hub the socket belongs to.</param>
/// <param name="DeviceOwnerId">The owner of <paramref name="DeviceId"/>.</param>
/// <param name="HubToken">The token the hub authenticated with.</param>
public sealed record HubSocketSubject(Guid DeviceId, Guid DeviceOwnerId, string HubToken) : ConnectionSubject
{
    public override bool IsAffectedBy(AuthorityChange change) => change switch
    {
        DeviceChanged device => device.RecipientId is null && device.DeviceId == DeviceId,
        UserChanged user => user.UserId == DeviceOwnerId,
        _ => false
    };

    protected override string Describe() => $"hub socket (hub [{DeviceId}])";
}

/// <summary>What a connection authenticated with: a login session or an API token.</summary>
/// <param name="UserId">The user the connection acts as.</param>
public closed record ConnectionCredential(Guid UserId)
{
    public bool IsAffectedBy(AuthorityChange change) => change switch
    {
        UserChanged user => user.UserId == UserId,
        SessionChanged changed => this is SessionCredential session && session.SessionId == changed.SessionId,
        ApiTokenChanged changed => this is ApiTokenCredential token && token.TokenId == changed.TokenId,
        _ => false
    };
}

/// <param name="UserId">The user the session belongs to.</param>
/// <param name="SessionToken">The session token the connection authenticated with.</param>
public sealed record SessionCredential(Guid UserId, string SessionToken) : ConnectionCredential(UserId)
{
    /// <summary>The id the session is stored under in Redis. A <see cref="SessionChanged"/> carries this id.</summary>
    public string SessionId { get; } = SessionIds.FromToken(SessionToken);

    /// <summary>Overridden so the session token and session id are never written to a log.</summary>
    public override string ToString() => $"session of user [{UserId}]";
}

/// <param name="UserId">The user the token belongs to.</param>
/// <param name="TokenId">The API token the connection authenticated with.</param>
public sealed record ApiTokenCredential(Guid UserId, Guid TokenId) : ConnectionCredential(UserId)
{
    public override string ToString() => $"API token [{TokenId}] of user [{UserId}]";
}

/// <summary>A public share, as it was when the connection was let onto it.</summary>
/// <param name="PublicShareId">The public share the connection controls.</param>
/// <param name="OwnerId">The share's owner. The connection is closed when the owner is deactivated.</param>
/// <param name="PasswordStamp">
/// The share's password stamp when the connection was let in. Null when the share had no password. The stamp
/// changes when a password is set or changed, which closes the connection.
/// </param>
public sealed record PublicShareAccess(Guid PublicShareId, Guid OwnerId, Guid? PasswordStamp)
{
    public bool IsAffectedBy(AuthorityChange change) => change switch
    {
        PublicShareChanged share => share.PublicShareId == PublicShareId,
        UserChanged user => user.UserId == OwnerId,
        _ => false
    };

    public override string ToString() => $"public share [{PublicShareId}]";
}
