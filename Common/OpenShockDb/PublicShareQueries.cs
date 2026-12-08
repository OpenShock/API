namespace OpenShock.Common.OpenShockDb;

public static class PublicShareQueries
{
    /// <summary>
    /// Filters to the public shares a visitor can use at <paramref name="now"/>: not expired, and the owner's account
    /// is active. It does not check the share's password.
    /// </summary>
    public static IQueryable<PublicShare> OpenToVisitors(this IQueryable<PublicShare> publicShares, DateTime now) =>
        publicShares.Where(x => (x.ExpiresAt == null || x.ExpiresAt > now) && x.Owner.UserDeactivation == null);
}
