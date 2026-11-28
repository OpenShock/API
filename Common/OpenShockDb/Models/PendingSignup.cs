namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// A signup that has not shown yet that its email address belongs to whoever started it. It is not an
/// account: nothing can sign in with it, and it does not reserve the address, so any number of them can
/// exist for one address. The username is kept from others for a short while only
/// (<c>Duration.PendingSignupUsernameReservation</c>), after which other signups may ask for it too.
/// The account is created when the code mailed to the address is entered in a browser that holds the
/// signup (see <c>SignupBrowserCookie</c>), and whichever signup does that first gets the address and
/// the name.
/// </summary>
/// <remarks>
/// Carries the credential the account will have: a password hash, an OAuth identity, or both never. It
/// is kept here and not on a user row so that a credential chosen by someone who merely typed an
/// address can never end up on an account before the address is verified.
/// </remarks>
public sealed class PendingSignup
{
    /// <summary>Primary key. Becomes the id of the account this signup turns into.</summary>
    public Guid Id { get; init; }

    /// <summary>Lowercased address the code is mailed to.</summary>
    public required string Email { get; init; }

    public required string Username { get; init; }

    /// <summary>Password hash for a password signup, null for an OAuth signup.</summary>
    public string? PasswordHash { get; init; }

    /// <summary>Provider of the OAuth identity that started this signup, null for a password signup.</summary>
    public string? OAuthProviderKey { get; init; }

    /// <summary>Id of that identity at the provider. An identity has at most one pending signup.</summary>
    public string? OAuthExternalId { get; init; }

    public string? OAuthDisplayName { get; init; }

    /// <summary>
    /// Hash of the code last mailed, bound to this signup's id. Seeded with a throwaway value on creation
    /// and replaced by the email outbox delivery job every time it sends, so only the newest mail's code
    /// works and the queue never holds a usable one.
    /// </summary>
    public required string CodeHash { get; set; }

    /// <summary>When the current code was mailed. Null until the first mail went out; no code is accepted before.</summary>
    public DateTime? CodeSentAt { get; set; }

    /// <summary>Wrong codes entered against the current code. Reset when a new code is mailed.</summary>
    public int FailedAttempts { get; set; }

    /// <summary>The automation token that started this signup, carried over to the account.</summary>
    public Guid? CreatedByAutomationTokenId { get; init; }

    public DateTime CreatedAt { get; init; }

    // Navigations
    public AutomationToken? CreatedByAutomationToken { get; init; }
}
