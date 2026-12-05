using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Extensions;

public static class ApiTokenExtensions
{
    /// <summary>
    /// Whether this token may still control shockers at <paramref name="now"/>: it has not expired and still
    /// carries <see cref="PermissionType.Shockers_Use"/>. A paused token keeps this authority, it just sends nothing.
    /// </summary>
    /// <remarks>
    /// Checked again on connections that outlive their authentication, such as live control, so a token that
    /// expired or lost the permission cannot keep using a connection it opened while it was valid.
    /// </remarks>
    public static bool CanControlShockers(this ApiToken token, DateTime now) =>
        (token.ValidUntil is null || token.ValidUntil >= now) &&
        token.Permissions.IsAllowed(PermissionType.Shockers_Use);
}
