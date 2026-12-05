using System.Collections.Frozen;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// What a connection may do right now, as last read from the database. Immutable: a change produces a new grant
/// that replaces this one as a whole, so a reader never sees half of an update.
/// </summary>
public sealed record Grant
{
    /// <summary>A grant that allows going on and carries nothing else.</summary>
    public static readonly Grant Empty = new();

    /// <summary>What the authenticating API token grants, null when the connection did not use one.</summary>
    public TokenGrant? Token { get; init; }

    /// <summary>
    /// The shockers a live control connection may control and how, by shocker id. Empty for other connections.
    /// </summary>
    public FrozenDictionary<Guid, ShockerGrant> Shockers { get; init; } = FrozenDictionary<Guid, ShockerGrant>.Empty;

    /// <summary>When the grant ends on its own (a token or public share reaching its expiry), if it does.</summary>
    public DateTime? ExpiresAt { get; init; }

    public bool IsExpired(DateTime now) => ExpiresAt is { } expiresAt && expiresAt < now;
}

/// <summary>What an API token grants to a connection that authenticated with it.</summary>
public sealed record TokenGrant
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

    /// <summary>Whether both grant exactly the same: pause state, permissions and control limits.</summary>
    public bool GrantsTheSameAs(TokenGrant other) =>
        Paused == other.Paused &&
        Permissions.SequenceEqual(other.Permissions) &&
        Limits.Equals(other.Limits);
}

/// <summary>What a user may do with one shocker: the shocker's own settings combined with their share, if any.</summary>
public sealed record ShockerGrant(bool Paused, SharePermsAndLimits PermsAndLimits);
