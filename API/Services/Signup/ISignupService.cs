using OpenShock.API.Services.Account;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;

namespace OpenShock.API.Services.Signup;

/// <summary>
/// Signups whose address is not verified yet: starting one, mailing its activation code, and turning it
/// into an account once that code is entered. See <see cref="PendingSignup"/>.
/// </summary>
public interface ISignupService
{
    /// <summary>
    /// Starts a signup with a password. No account exists until the address is verified: this records a
    /// <see cref="PendingSignup"/> and mails its activation code, see <see cref="ActivatePendingSignupAsync"/>.
    /// With mail disabled no code could ever arrive, so the account is created right away instead.
    /// </summary>
    /// <param name="email"></param>
    /// <param name="username"></param>
    /// <param name="password"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>
    /// The <see cref="PendingSignup"/> (or, with mail disabled, the <see cref="User"/>).
    /// <see cref="AccountWithEmailOrUsernameExists"/> when an account has the address or the username, a
    /// signup started within the last hour has the username, or either is blacklisted.
    /// <see cref="TooManyActivationEmails"/> when the address was mailed too many activation codes already.
    /// </returns>
    Task<SignupResult> SignUpAsync(string email, string username, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a signup with an OAuth identity, replacing any signup that identity left unfinished. When the
    /// provider verified the address (or mail is disabled) the account is created right away with the
    /// identity linked. Otherwise this records a <see cref="PendingSignup"/> and mails its activation code,
    /// like <see cref="SignUpAsync"/>. Only call this for a caller who just signed in with the identity.
    /// </summary>
    /// <param name="email">Email to sign up with.</param>
    /// <param name="username">Desired username.</param>
    /// <param name="provider">OAuth provider key (e.g., "discord").</param>
    /// <param name="providerAccountId">External account id from the provider.</param>
    /// <param name="providerAccountName">Display name from the provider, if any.</param>
    /// <param name="isEmailTrusted">The provider verified that <paramref name="email"/> belongs to the identity.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>See <see cref="SignUpAsync"/>.</returns>
    Task<SignupResult> SignUpWithOAuthAsync(string email, string username, string provider, string providerAccountId, string? providerAccountName, bool isEmailTrusted, CancellationToken cancellationToken = default);

    /// <summary>The signup an OAuth identity started and has not completed, if there is one.</summary>
    Task<PendingSignup?> GetPendingSignupByOAuthIdentityAsync(string provider, string providerAccountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The pending signup that <paramref name="usernameOrEmail"/> and <paramref name="password"/> were
    /// signed up with, if there is one. Whoever knows the password a signup carries is whoever started it,
    /// which is what holding the signup means (see <see cref="OpenShock.Common.Authentication.SignupBrowserCookie"/>).
    /// </summary>
    /// <remarks>
    /// Any number of signups can wait on one address, each with a password of its own, so the newest few
    /// are all tried. Does the work of at least one password check either way, like a sign-in to an
    /// account that does not exist.
    /// </remarks>
    Task<Guid?> FindPendingSignupByCredentialsAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a pending signup with the code mailed to its address, creating the account. Only call this
    /// for a caller who holds the signup (<see cref="OpenShock.Common.Authentication.SignupBrowserCookie"/>):
    /// the code shows the address is read by whoever enters it, the cookie that they are the one who chose
    /// the credential the account gets. Neither is worth anything alone.
    /// </summary>
    /// <param name="pendingSignupId"></param>
    /// <param name="code">Code from the activation email.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>
    /// The created <see cref="User"/>. <see cref="ActivationCodeInvalid"/> for a wrong code, which counts
    /// against the few attempts a mailed code gets. <see cref="ActivationCodeExpired"/> when the code is
    /// too old or used up and a new one has to be requested. <see cref="AccountWithEmailOrUsernameExists"/>
    /// when the address or the username was taken while the signup was pending; the signup is deleted, since
    /// it can never be completed. <see cref="NotFound"/> when there is no such signup (any more).
    /// </returns>
    Task<ActivationResult> ActivatePendingSignupAsync(Guid pendingSignupId, string code, CancellationToken cancellationToken = default);

    /// <summary>
    /// What a browser holding a pending signup needs to show its code form: where the code went, and
    /// whether <see cref="ResendActivationCodeAsync"/> would mail another one. Only call this for a caller
    /// who holds the signup. Null when there is no such signup (any more).
    /// </summary>
    Task<PendingSignupStatus?> GetPendingSignupStatusAsync(Guid pendingSignupId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Mails a pending signup a new activation code, which replaces the previous one. Only call this for a
    /// caller who holds the signup or its credential. Rate limited per signup: one email per 10 minutes,
    /// at most 5 per 24 hours (the signup email included), and capped per address across signups.
    /// </summary>
    /// <param name="pendingSignupId"></param>
    /// <param name="onlyIfNoUsableCode">
    /// Mail nothing while the code last mailed still works (or the first mail has yet to go out). That code
    /// may be on screen in another browser, opened from the link in the mail.
    /// </param>
    /// <param name="cancellationToken"></param>
    /// <returns>NotFound when there is nothing to resend (no such signup, or mail disabled).</returns>
    Task<Union3<Success, TooManyActivationEmails, NotFound>> ResendActivationCodeAsync(Guid pendingSignupId, bool onlyIfNoUsableCode = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a pending signup started within <c>Duration.PendingSignupUsernameReservation</c> has
    /// <paramref name="username"/>. Such a name is kept from other signups and from accounts changing their
    /// name, so whoever is entering their code does not lose the name while doing so. An older signup holds
    /// nothing: the name is open again, and the first signup to be completed with it gets it.
    /// </summary>
    Task<bool> IsUsernameReservedAsync(string username, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks <paramref name="username"/> for the rest of the current transaction against everyone else
    /// about to take it, a signup or an account changing its name. Whether the name is free only stays
    /// true while it is locked, so check that after this and write in the same transaction.
    /// </summary>
    /// <returns>False when someone else is taking the name right now. Treat it as taken.</returns>
    Task<bool> TryLockUsernameAsync(string username, CancellationToken cancellationToken = default);
}

public union SignupResult(User, PendingSignup, AccountWithEmailOrUsernameExists, TooManyActivationEmails);

public union ActivationResult(User, ActivationCodeInvalid, ActivationCodeExpired, AccountWithEmailOrUsernameExists, NotFound);

/// <param name="AttemptsRemaining">How many more wrong codes are accepted before a new code has to be requested.</param>
public sealed record ActivationCodeInvalid(int AttemptsRemaining);

public sealed class ActivationCodeExpired;

/// <summary>The address, or the signup, was mailed as many activation codes as it gets for now.</summary>
public sealed class TooManyActivationEmails;

/// <param name="Email"></param>
/// <param name="Username"></param>
/// <param name="ResendAvailableAt">When the resend cooldown ends. In the past when it is not running.</param>
/// <param name="ResendsRemaining">Activation mails left in the window, for the signup and for its address, whichever is fewer.</param>
public sealed record PendingSignupStatus(string Email, string Username, DateTime ResendAvailableAt, int ResendsRemaining);
