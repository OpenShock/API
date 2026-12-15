using OpenShock.Common.Constants;

namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// A pending or completed email-change request. The row is created when an authenticated user
/// asks to change their email, and consumed when they enter the code mailed to the
/// new address. The user's <see cref="User.Email"/> is only updated on consumption.
/// </summary>
public sealed class UserEmailChange : IMailCodeRequest
{
    /// <summary>
    /// Identifier held by the browser that asked for the change (see <c>FlowBrowserCookie</c>), and carried in the mailed link so the page it opens can tell whether it is that browser.
    /// </summary>
    public Guid Id { get; init; }

    /// <summary>
    /// User this email change belongs to.
    /// </summary>
    public required Guid UserId { get; init; }

    /// <summary>
    /// The user's email address at the time the request was created. Preserved for audit; not
    /// part of the verification predicate (the version counter handles that).
    /// </summary>
    public required string OldEmail { get; init; }

    /// <summary>
    /// The email address the user wants to switch to. Written to <see cref="User.Email"/> when
    /// the mailed code is entered.
    /// </summary>
    public required string NewEmail { get; init; }

    /// <summary>
    /// Hash of the code mailed to <see cref="NewEmail"/> (see <c>MailCode</c>). The code itself is never stored.
    /// Seeded with a code nobody was told when the request is created, and re-minted by the email outbox consumer on every (re)send, so the queue never holds a usable code.
    /// See <see cref="EmailOutboxMessage"/>.
    /// </summary>
    public required string CodeHash { get; set; }

    /// <summary>Wrong codes entered for the mailed code. Reset to zero when a new one is mailed.</summary>
    public int FailedAttempts { get; set; }

    /// <summary>
    /// Snapshot of <see cref="User.SecurityStamp"/> at the moment this request was created.
    /// The change is only valid while this still matches the user's current stamp, so any
    /// password or other email change going through first silently invalidates this one.
    /// </summary>
    public required Guid SecurityStampAtCreate { get; init; }

    /// <summary>
    /// When the code was entered and the email was actually changed. Null while the
    /// request is still pending.
    /// </summary>
    public DateTime? UsedAt { get; set; }

    /// <summary>
    /// When the request was created. Combined with <see cref="Duration.EmailChangeRequestLifetime"/>
    /// to enforce the code's expiry.
    /// </summary>
    public DateTime CreatedAt { get; init; }

    // Navigations
    public User User { get; init; } = null!;
}
