namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// A user's custom control dashboard. The layout is opaque JSON owned by the frontend.
/// </summary>
public sealed class Dashboard
{
    public Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required string Name { get; set; }

    /// <summary>
    /// JSON object stored as jsonb, so its formatting and key order are not preserved.
    /// </summary>
    public required string Layout { get; set; }

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; set; }

    // Navigations
    public User User { get; init; } = null!;
}
