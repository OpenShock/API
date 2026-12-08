namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Decides whether an open connection still has access and reads its grant. This is the only place that makes
/// that decision, for every kind of long-lived connection in every service.
/// </summary>
public interface IGrantResolver
{
    /// <returns>The connection's current grant, or null when it no longer has access.</returns>
    Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken);
}
