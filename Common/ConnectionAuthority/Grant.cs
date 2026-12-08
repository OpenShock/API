using System.Collections.Frozen;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// A connection's current permissions, as last read from the database. A grant is immutable. A check produces a
/// new grant that replaces the old one as a whole, so code reading a grant never sees a half-applied update.
/// </summary>
public sealed record Grant
{
    /// <summary>A grant with no token, no shockers and no expiry. It only says that the connection may stay open.</summary>
    public static readonly Grant Empty = new();

    /// <summary>
    /// The pause state, permissions and limits of the API token the connection authenticated with. Null when it did
    /// not use an API token.
    /// </summary>
    public TokenGrant? Token { get; init; }

    /// <summary>
    /// The shockers a live control connection may control, keyed by shocker id, with the permissions and limits for
    /// each. Empty for other kinds of connection.
    /// </summary>
    public FrozenDictionary<Guid, ShockerGrant> Shockers { get; init; } = FrozenDictionary<Guid, ShockerGrant>.Empty;

    /// <summary>
    /// When the grant expires because the API token, session or public share behind it expires. Null when none of
    /// them has an expiry.
    /// </summary>
    public DateTime? ExpiresAt { get; init; }

    public bool IsExpired(DateTime now) => ExpiresAt is { } expiresAt && expiresAt < now;
}

/// <summary>
/// The parts of an API token that affect a connection: pause state, permissions and control limits. Immutable.
/// Compare two with <see cref="GrantsTheSameAs"/>.
/// </summary>
public sealed class TokenGrant
{
    public required bool Paused { get; init; }
    public required IReadOnlyList<PermissionType> Permissions { get; init; }
    public required ApiTokenControlLimits Limits { get; init; }

    public static TokenGrant From(ApiToken token) => new()
    {
        Paused = token.ShockerControlPaused,
        Permissions = [.. token.Permissions],
        Limits = ApiTokenControlLimits.FromToken(token)
    };

    /// <summary>True when both have the same pause state, permissions and control limits.</summary>
    public bool GrantsTheSameAs(TokenGrant other) =>
        Paused == other.Paused &&
        Permissions.SequenceEqual(other.Permissions) &&
        Limits.Equals(other.Limits);
}

/// <summary>
/// What a user may do with one shocker. It is paused when the shocker or the user's share is paused. The
/// permissions and limits are the shocker's own, narrowed by the user's share when there is one.
/// </summary>
public sealed record ShockerGrant(bool Paused, SharePermsAndLimits PermsAndLimits);
