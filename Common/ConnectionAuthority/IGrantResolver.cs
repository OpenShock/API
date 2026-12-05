namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The one place that decides whether an open connection may go on and what it may do. Every long-lived
/// connection asks here, whatever it is and whichever service holds it.
/// </summary>
public interface IGrantResolver
{
    /// <returns>What the connection may do now, or null when it may not go on at all.</returns>
    Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken);
}
