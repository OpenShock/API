namespace OpenShock.API.Controller.Admin.DTOs;

/// <summary>A signup whose address is not verified yet. Never carries its credential or its code.</summary>
public sealed class PendingSignupDto
{
    public required Guid Id { get; init; }
    public required string Email { get; init; }
    public required string Username { get; init; }

    /// <summary>Provider of the OAuth identity the signup was started with, null for a password signup.</summary>
    public required string? OAuthProvider { get; init; }

    /// <summary>When the current code was mailed, null while none has been.</summary>
    public required DateTime? CodeSentAt { get; init; }

    /// <summary>Wrong codes entered against the current code.</summary>
    public required int FailedAttempts { get; init; }

    public required Guid? CreatedByAutomationTokenId { get; init; }
    public required DateTime CreatedAt { get; init; }
}
