namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// A long-lived connection as the <see cref="ConnectionAuthorityRegistry"/> sees it.
/// </summary>
public interface IAuthorizedConnection
{
    /// <summary>
    /// Called with what the connection may do now, each time that was read. The grant is also kept on the
    /// connection's <see cref="ConnectionHandle"/>.
    /// </summary>
    /// <remarks>
    /// Most connections read the grant from their handle whenever they need it and can go on under any grant, which
    /// is the default here.
    /// </remarks>
    /// <returns>False when the connection cannot go on under this grant and has to be closed.</returns>
    bool TryApplyGrant(Grant grant) => true;

    /// <summary>
    /// Close the connection: it may no longer go on. Called at most once. Must not throw for a connection that is
    /// already closing or not open yet.
    /// </summary>
    Task CloseAsync();
}
