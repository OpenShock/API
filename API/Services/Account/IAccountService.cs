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
    /// Returns true if the given email belongs to an account. A pending signup is not one and does not
    /// reserve its address.
    /// </summary>
    Task<bool> IsEmailRegisteredAsync(string email, CancellationToken cancellationToken = default);

    public Task<Union5<Success, CannotDeactivatePrivilegedAccount, AccountDeactivationAlreadyInProgress, Unauthorized, NotFound>> DeactivateAccountAsync(Guid executingUserId, Guid userId, bool deleteLater = true, string? reason = null, CancellationToken cancellationToken = default);

    public Task<Union3<Success, Unauthorized, NotFound>> ReactivateAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <paramref name="securityStamp"/> is still the account's. It changes whenever the password or
    /// the address does, so a stamp read before a credential was checked tells whether that check still
    /// stands.
    /// </summary>
    public Task<bool> IsSecurityStampCurrentAsync(Guid userId, Guid securityStamp, CancellationToken cancellationToken = default);

    public Task<Union4<Success, CannotDeletePrivilegedAccount, Unauthorized, NotFound>> DeleteAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes an automation token and every account it created, and closes the connections those accounts had
    /// open. Refused while any of those accounts has a privileged role. This method does not check who is calling;
    /// the caller must.
    /// </summary>
    /// <param name="executingUserId">The admin deleting the token. Recorded in the audit log.</param>
    /// <param name="automationTokenId"></param>
    /// <param name="cancellationToken"></param>
    public Task<Union3<Success, CannotDeletePrivilegedAccount, NotFound>> DeleteAutomationTokenWithAccountsAsync(Guid executingUserId, Guid automationTokenId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a user by credentials
    /// </summary>
    /// <param name="usernameOrEmail"></param>
    /// <param name="password"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union6<User, NotFound, AccountDeactivated, AccountNotActivated, AccountIsOAuthOnly, PendingSignupCredentials>> GetAccountByCredentialsAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the mailed code of a password reset without using it up. A wrong code counts as an attempt.
    /// </summary>
    /// <returns><see cref="NotFound"/> when there is no such reset, or it was used, expired or superseded.</returns>
    public Task<Union3<Success, MailCodeInvalid, NotFound>> CheckPasswordResetCodeAsync(Guid passwordResetId, string code, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new password reset request and queues the mail carrying its code.
    /// </summary>
    /// <param name="email"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>The id of the new reset, which the browser that asked for it is given.</returns>
    public Task<Union4<PasswordResetCreated, TooManyPasswordResets, AccountDeactivated, NotFound>> CreatePasswordResetFlowAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a password reset with its mailed code and sets a new password. All sessions are signed
    /// out; OAuth links and API tokens are kept. A wrong code counts as an attempt.
    /// </summary>
    public Task<Union4<Success, MailCodeInvalid, AccountDeactivated, NotFound>> CompletePasswordResetFlowAsync(Guid passwordResetId, string code, string newPassword, CancellationToken cancellationToken = default);
    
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
    /// Creates a new email change request and sends a code to the new address.
    /// The email change is not applied until the user confirms via <see cref="TryVerifyEmailAsync"/>.
    /// </summary>
    /// <param name="userId">Id of the user whose email is being changed.</param>
    /// <param name="newEmail">Requested new email address.</param>
    /// <param name="actorId">User that called this</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<Union7<EmailChangeCreated, EmailAlreadyInUse, EmailUnchanged, TooManyEmailChanges, AccountNotActivated, AccountDeactivated, NotFound>> CreateEmailChangeFlowAsync(Guid userId, string newEmail, Guid? actorId, CancellationToken cancellationToken = default);

    /// <summary>The newest email change of a user that can still be confirmed, or null when there is none.</summary>
    Task<PendingEmailChange?> GetPendingEmailChangeAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Confirms a pending email change with the code mailed to the new address. On success the user's email is updated.
    /// Returns <see cref="NotFound"/> when there is no such change, or it was used, expired or superseded.
    /// Returns <see cref="MailCodeInvalid"/> for a wrong code, which counts as an attempt.
    /// Returns <see cref="EmailAlreadyInUse"/> when the new address was claimed by another account between
    /// request creation and verification (race condition).
    /// </summary>
    /// <param name="userId">
    /// The signed-in user confirming the change. The code is mailed to an address the account does not
    /// control yet, so it only counts when presented from a session of the account that requested it.
    /// </param>
    /// <param name="emailChangeId"></param>
    /// <param name="code"></param>
    /// <param name="cancellationToken"></param>
    Task<Union4<VerifyEmailSuccess, MailCodeInvalid, NotFound, EmailAlreadyInUse>> TryVerifyEmailAsync(Guid userId, Guid emailChangeId, string code, CancellationToken cancellationToken = default);
}

/// <summary>
/// The credentials are not those of an account, but of a signup that was never completed. Whoever sent
/// them is whoever started it.
/// </summary>
public sealed record PendingSignupCredentials(Guid PendingSignupId);

public sealed record VerifyEmailSuccess(Guid UserId, string OldEmail, string NewEmail);

public sealed record PasswordResetCreated(Guid PasswordResetId);
public sealed record EmailChangeCreated(Guid EmailChangeId);
public sealed record PendingEmailChange(Guid Id, string NewEmail);

/// <summary>A mailed code was wrong, or can no longer be used because it expired or was guessed at too often.</summary>
public sealed class MailCodeInvalid;

public sealed class AccountIsOAuthOnly;
public sealed class AccountNotActivated;
public sealed class AccountDeactivated;
public sealed class AccountWithEmailOrUsernameExists;
public sealed class CannotDeactivatePrivilegedAccount;
public sealed class AccountDeactivationAlreadyInProgress;
public sealed class CannotDeletePrivilegedAccount;
public sealed class TooManyPasswordResets;
public sealed class Unauthorized;

public sealed class UsernameTaken;

public sealed class RecentlyChanged;

public sealed class EmailTaken;
public sealed class EmailInvalid;

public sealed class EmailAlreadyInUse;
public sealed class EmailUnchanged;
public sealed class TooManyEmailChanges;
