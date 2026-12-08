namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// What the <see cref="ConnectionAuthorityRegistry"/> needs from a long-lived connection: a way to hand it a new
/// grant and a way to close it.
/// </summary>
public interface IAuthorizedConnection
{
    /// <summary>
    /// Called after every successful check with the grant that was read. The same grant is also available as
    /// <see cref="ConnectionHandle.Grant"/>.
    /// </summary>
    /// <remarks>
    /// The default accepts every grant. That suits connections that read the grant from their handle when they need
    /// it. Override it for a connection that cannot continue once its grant differs from the one it opened with.
    /// </remarks>
    /// <returns>False when the connection cannot continue under this grant. It is then closed.</returns>
    bool TryApplyGrant(Grant grant) => true;

    /// <summary>
    /// Closes the connection because it was revoked. Called at most once. Must not throw when the connection is
    /// already closing or was never opened.
    /// </summary>
    /// <param name="reason">
    /// Why it was revoked. Where the protocol allows it, tell the client, so it can tell lost access apart from a
    /// server-side problem after which it may simply reconnect.
    /// </param>
    Task CloseAsync(RevokeReason reason);
}
