namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// Marks an account that kept sending requests after being told it sent too many, for an admin to look at.
/// An account has at most one: further violations add to it until an admin dismisses it.
/// </summary>
public sealed class UserRateLimitFlag
{
    public Guid Id { get; init; }

    public required Guid UserId { get; init; }

    /// <summary>Requests refused for being too many, counted since the flag was raised.</summary>
    public int ViolationCount { get; set; }

    /// <summary>The endpoints those requests went to, as method and route.</summary>
    public List<string> Endpoints { get; set; } = [];

    public DateTime CreatedAt { get; init; }

    public DateTime LastViolationAt { get; set; }

    // Navigations
    public User User { get; init; } = null!;
}
