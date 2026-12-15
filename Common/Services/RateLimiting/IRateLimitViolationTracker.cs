namespace OpenShock.Common.Services.RateLimiting;

/// <summary>
/// Keeps count of the requests an account had refused for being too many, and flags the account for the
/// admins once that is more than a client that merely misjudged a limit would manage.
/// </summary>
public interface IRateLimitViolationTracker
{
    /// <summary>
    /// Counts one refused request of <paramref name="userId"/> to <paramref name="endpoint"/> (see
    /// <see cref="RateLimitViolationTracker.DescribeEndpoint"/>).
    /// </summary>
    Task RecordAsync(Guid userId, string endpoint, CancellationToken cancellationToken = default);
}
