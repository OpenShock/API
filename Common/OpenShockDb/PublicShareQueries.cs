namespace OpenShock.Common.OpenShockDb;

public static class PublicShareQueries
{
    /// <summary>
    /// The public shares a visitor can still reach at <paramref name="now"/>: not expired, and their owner's
    /// account is active. Says nothing about a share's password.
    /// </summary>
    public static IQueryable<PublicShare> OpenToVisitors(this IQueryable<PublicShare> publicShares, DateTime now) =>
        publicShares.Where(x => (x.ExpiresAt == null || x.ExpiresAt > now) && x.Owner.UserDeactivation == null);
}
