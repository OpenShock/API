using OpenShock.Common.Constants;

namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// A pending or completed password reset request, created when a user (or someone with knowledge
/// of their email) initiates the reset flow. The row is consumed when the mailed code is submitted
/// with a new password.
/// </summary>
public sealed class UserPasswordReset : IMailCodeRequest
{
    /// <summary>
    /// Identifier held by the browser that asked for the reset (see <c>FlowBrowserCookie</c>), and carried in the mailed link so the page it opens can tell whether it is that browser.
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// User this reset request belongs to.
    /// </summary>
    public required Guid UserId { get; init; }

    /// <summary>
    /// Hash of the mailed code (see <c>MailCode</c>). The code itself is never stored.
    /// Seeded with a code nobody was told when the request is created, and re-minted by the email outbox consumer on every (re)send, so the queue never holds a usable code and a resend supersedes earlier ones.
    /// See <see cref="EmailOutboxMessage"/>.
    /// </summary>
    public required string CodeHash { get; set; }

    /// <summary>Wrong codes entered for the mailed code. Reset to zero when a new one is mailed.</summary>
    public int FailedAttempts { get; set; }

    /// <summary>
    /// Snapshot of <see cref="User.SecurityStamp"/> at the moment this request was created.
    /// The reset is only valid while this still matches the user's current stamp, so any
    /// password (or email) change through any path silently invalidates every outstanding
    /// reset.
    /// </summary>
    public required Guid SecurityStampAtCreate { get; init; }

    /// <summary>
    /// When the reset was consumed. Null while the request is still pending.
    /// </summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>
    /// When the reset was created. Combined with <see cref="Duration.PasswordResetRequestLifetime"/>
    /// to enforce the code's expiry.
    /// </summary>
    public DateTime CreatedAt { get; init; }

    // Navigations
    public User User { get; init; } = null!;
}
