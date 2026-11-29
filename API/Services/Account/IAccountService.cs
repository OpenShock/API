using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;
using OpenShock.Common.Validation;

namespace OpenShock.API.Services.Account;

/// <summary>
/// Handles account related operations like signup, login, password reset, email verification, etc.
/// </summary>
public interface IAccountService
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
    /// signup started within the last hour has the username, either is blacklisted, or the address was
    /// mailed too many activation codes already.
    /// </returns>
    Task<SignupResult> SignUpAsync(string email, string username, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a signup with an OAuth identity, replacing any signup that identity left unfinished. When the
    /// provider verified the address (or mail is disabled) the account is created right away with the
    /// identity linked. Otherwise this records a <see cref="PendingSignup"/> and mails its activation code,
    /// like <see cref="SignUpAsync"/>. Only call this for a caller who just signed in with the identity.
    /// </summary>
    /// <param name="email">Email to sign up with.</param>
    /// <param name="username">Desired unique username.</param>
    /// <param name="provider">e.g. "discord"</param>
    /// <param name="providerAccountId">external subject/id from provider</param>
    /// <param name="providerAccountName">display name from provider</param>
    /// <param name="isEmailTrusted">The provider verified that <paramref name="email"/> belongs to the identity.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>See <see cref="SignUpAsync"/>.</returns>
    Task<SignupResult> SignUpWithOAuthAsync(string email, string username, string provider, string providerAccountId, string? providerAccountName, bool isEmailTrusted, CancellationToken cancellationToken = default);

    /// <summary>The signup an OAuth identity started and has not completed, if there is one.</summary>
    Task<PendingSignup?> GetPendingSignupByOAuthIdentityAsync(string provider, string providerAccountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true if the given email belongs to an account. A pending signup is not one and does not
    /// reserve its address.
    /// </summary>
    Task<bool> IsEmailRegisteredAsync(string email, CancellationToken cancellationToken = default);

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
    /// when the address or the username was taken while the signup was pending. <see cref="NotFound"/>
    /// when there is no such signup (any more).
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
    /// <param name="cancellationToken"></param>
    /// <returns>NotFound when there is nothing to resend (no such signup, or mail disabled).</returns>
    Task<Union3<Success, TooManyActivationResends, NotFound>> ResendActivationCodeAsync(Guid pendingSignupId, CancellationToken cancellationToken = default);

    public Task<Union5<Success, CannotDeactivatePrivilegedAccount, AccountDeactivationAlreadyInProgress, Unauthorized, NotFound>> DeactivateAccountAsync(Guid executingUserId, Guid userId, bool deleteLater = true, string? reason = null, CancellationToken cancellationToken = default);

    public Task<Union3<Success, Unauthorized, NotFound>> ReactivateAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default);

    public Task<Union4<Success, CannotDeletePrivilegedAccount, Unauthorized, NotFound>> DeleteAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a user by credentials
    /// </summary>
    /// <param name="usernameOrEmail"></param>
    /// <param name="password"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union6<User, NotFound, AccountDeactivated, AccountNotActivated, AccountIsOAuthOnly, PendingSignupCredentials>> GetAccountByCredentialsAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if a password reset request exists and the secret is valid
    /// </summary>
    /// <param name="passwordResetId"></param>
    /// <param name="secret"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union3<Success, NotFound, SecretInvalid>> CheckPasswordResetExistsAsync(Guid passwordResetId, string secret, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new password reset request and send the email if successful
    /// </summary>
    /// <param name="email"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union4<Success, TooManyPasswordResets, AccountDeactivated, NotFound>> CreatePasswordResetFlowAsync(string email, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Completes a password reset process, sets a new password. All sessions are signed out; OAuth links
    /// and API tokens are kept.
    /// </summary>
    /// <param name="passwordResetId"></param>
    /// <param name="secret"></param>
    /// <param name="newPassword"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union4<Success, NotFound, AccountDeactivated, SecretInvalid>> CompletePasswordResetFlowAsync(Guid passwordResetId, string secret, string newPassword, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Check the availability of a email
    /// </summary>
    /// <param name="email"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union2<Success, EmailTaken>> CheckEmailAvailability(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check the availability of a username
    /// </summary>
    /// <param name="username"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union3<Success, UsernameTaken, UsernameError>> CheckUsernameAvailabilityAsync(string username, CancellationToken cancellationToken = default);

    /// <summary>
    /// Change the username of a user
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="username"></param>
    /// <param name="actorId">User that performed this change</param>
    /// <param name="ignoreLimit">Ignore the username change limit, set this to true when an admin is changing the username</param>
    /// <param name="cancellationToken"></param>
    /// <returns>Success, or the reason the username couldn't be changed (taken, invalid, changed too recently, account deactivated, or user not found)</returns>
    public Task<Union6<Success, UsernameTaken, UsernameError, RecentlyChanged, AccountDeactivated, NotFound>> ChangeUsernameAsync(Guid userId, string username, Guid? actorId, bool ignoreLimit = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Change the email of a user
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="email"></param>
    /// <param name="actorId">User that performed this change</param>
    /// <param name="cancellationToken"></param>
    /// <returns>Success, or the reason the email couldn't be changed (already taken, not a valid address, or user not found)</returns>
    public Task<Union4<Success, EmailTaken, EmailInvalid, NotFound>> ChangeEmail(Guid userId, string email, Guid? actorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Change the password of a user
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="newPassword"></param>
    /// <param name="actorId">User that performed this change</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union4<Success, AccountNotActivated, AccountDeactivated, NotFound>> ChangePasswordAsync(Guid userId, string newPassword, Guid? actorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new email change request and sends a verification email to the new address.
    /// The email change is not applied until the user confirms via <see cref="TryVerifyEmailAsync"/>.
    /// </summary>
    /// <param name="userId">Id of the user whose email is being changed.</param>
    /// <param name="newEmail">Requested new email address.</param>
    /// <param name="actorId">User that called this</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union7<Success, EmailAlreadyInUse, EmailUnchanged, TooManyEmailChanges, AccountNotActivated, AccountDeactivated, NotFound>> CreateEmailChangeFlowAsync(Guid userId, string newEmail, Guid? actorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies a pending email change using the supplied token. On success the user's email is updated.
    /// Returns <see cref="NotFound"/> when the token is invalid, expired, or already used.
    /// Returns <see cref="EmailAlreadyInUse"/> when the new address was claimed by another account between
    /// request creation and verification (race condition).
    /// </summary>
    /// <param name="token"></param>
    /// <param name="userId">
    /// The signed-in user confirming the change. The token is mailed to an address the account does not
    /// control yet, so it only counts when presented from a session of the account that requested it.
    /// </param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<Union3<VerifyEmailSuccess, NotFound, EmailAlreadyInUse>> TryVerifyEmailAsync(string token, Guid userId, CancellationToken cancellationToken = default);
}

public union SignupResult(User, PendingSignup, AccountWithEmailOrUsernameExists);

public union ActivationResult(User, ActivationCodeInvalid, ActivationCodeExpired, AccountWithEmailOrUsernameExists, NotFound);

/// <param name="AttemptsRemaining">How many more wrong codes are accepted before a new code has to be requested.</param>
public sealed record ActivationCodeInvalid(int AttemptsRemaining);

public sealed class ActivationCodeExpired;

/// <param name="Email"></param>
/// <param name="Username"></param>
/// <param name="ResendAvailableAt">When the resend cooldown ends. In the past when it is not running.</param>
/// <param name="ResendsRemaining">Activation mails left in the window, for the signup and for its address, whichever is fewer.</param>
public sealed record PendingSignupStatus(string Email, string Username, DateTime ResendAvailableAt, int ResendsRemaining);

/// <summary>
/// The credentials are not those of an account, but of a signup that was never completed. Whoever sent
/// them is whoever started it.
/// </summary>
public sealed record PendingSignupCredentials(Guid PendingSignupId);

public sealed record VerifyEmailSuccess(Guid UserId, string OldEmail, string NewEmail);

public sealed class AccountIsOAuthOnly;
public sealed class AccountNotActivated;
public sealed class AccountDeactivated;
public sealed class AccountWithEmailOrUsernameExists;
public sealed class CannotDeactivatePrivilegedAccount;
public sealed class AccountDeactivationAlreadyInProgress;
public sealed class CannotDeletePrivilegedAccount;
public sealed class TooManyPasswordResets;
public sealed class TooManyActivationResends;
public sealed class SecretInvalid;
public sealed class Unauthorized;

public sealed class UsernameTaken;

public sealed class RecentlyChanged;

public sealed class EmailTaken;
public sealed class EmailInvalid;

public sealed class EmailAlreadyInUse;
public sealed class EmailUnchanged;
public sealed class TooManyEmailChanges;
