using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenShock.API.Services.Signup;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;
using OpenShock.Common.Services.Audit;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Services.Session;
using OpenShock.Common.Utils;
using OpenShock.Common.Validation;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.API.Services.Account;

/// <summary>
/// Default implementation of IAccountService
/// </summary>
public sealed class AccountService : IAccountService
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _redisPubService;
    private readonly ISessionService _sessionService;
    private readonly IAuditService _auditService;
    private readonly ISignupService _signups;
    private readonly IAvatarStorage _avatarStorage;
    private readonly ILogger<AccountService> _logger;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService">Used to notify the email outbox delivery job that mail was enqueued.</param>
    /// <param name="sessionService"></param>
    /// <param name="auditService"></param>
    /// <param name="signups">Signups that are not accounts yet: their credentials and the usernames they hold.</param>
    /// <param name="avatarStorage">The avatar of a deleted account is deleted from it.</param>
    /// <param name="logger"></param>
    public AccountService(OpenShockContext db, IRedisPubService redisPubService, ISessionService sessionService, IAuditService auditService, ISignupService signups, IAvatarStorage avatarStorage, ILogger<AccountService> logger)
    {
        _avatarStorage = avatarStorage;
        _db = db;
        _redisPubService = redisPubService;
        _sessionService = sessionService;
        _auditService =  auditService;
        _signups = signups;
        _logger = logger;
    }

    /// <summary>
    /// Seeds a random token hash for a freshly created request row. The plaintext is discarded
    /// immediately: the email outbox delivery job mints the real token (and overwrites this hash) when it
    /// sends, so this value is never the one delivered. It exists only to keep the column populated.
    /// </summary>
    private static string SeedTokenHash()
        => HashingUtils.HashToken(CryptoUtils.RandomString(AuthConstants.GeneratedTokenLength));

    private async Task<bool> IsPrivilegedAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Queries over the role_type[] column cannot be translated, so the roles are checked here.
        var roles = await _db.Users.Where(u => u.Id == userId).Select(u => u.Roles).FirstOrDefaultAsync(cancellationToken);
        return roles is not null && roles.Any(r => r is RoleType.Staff or RoleType.Admin or RoleType.System);
    }

    /// <inheritdoc />
    public Task<bool> IsEmailRegisteredAsync(string email, CancellationToken cancellationToken = default)
        => _db.Users.AnyAsync(u => u.Email == email, cancellationToken);

    /// <inheritdoc />
    public async Task<Union5<Success, CannotDeactivatePrivilegedAccount, AccountDeactivationAlreadyInProgress, Unauthorized, NotFound>> DeactivateAccountAsync(Guid executingUserId, Guid userId, bool deleteLater, string? reason = null, CancellationToken cancellationToken = default)
    {
        if (executingUserId != userId)
        {
            var isPrivileged = await IsPrivilegedAsync(executingUserId, cancellationToken);
            if (!isPrivileged)
            {
                return new Unauthorized();
            }
        }

        var user = await _db.Users.Include(u => u.UserDeactivation).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null) return new NotFound();

        if (user.Roles.Any(r => r is RoleType.Admin or RoleType.System))
        {
            return new CannotDeactivatePrivilegedAccount();
        }

        if (user.UserDeactivation is not null)
        {
            return new AccountDeactivationAlreadyInProgress();
        }

        await using (var transaction = await _db.Database.BeginTransactionAsync())
        {
            user.UserDeactivation = new UserDeactivation
            {
                DeactivatedUserId = userId,
                DeactivatedByUserId = executingUserId,
                DeleteLater = deleteLater,
            };
            
            await _db.SaveChangesAsync();

            await _auditService.LogAsync(
                userId,
                action: AuditAction.AccountDeactivated,
                actorId: executingUserId,
                metadata: new AccountDeactivatedMetadata(deleteLater),
                reason: reason
            );

            await transaction.CommitAsync();
        }

        await _redisPubService.SendAuthorityChanged(AuthorityChange.User(userId));

        // Remove all login sessions
        await _sessionService.DeleteSessionsByUserIdAsync(userId);

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union3<Success, Unauthorized, NotFound>> ReactivateAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.Include(u => u.UserDeactivation).FirstOrDefaultAsync(u => u.Id == userId && u.UserDeactivation != null, cancellationToken);
        if (user is null) return new NotFound();

        var deactivation = user.UserDeactivation!;
        bool isSelfReactivation =
            executingUserId == userId &&
            deactivation.DeactivatedByUserId == deactivation.DeactivatedUserId;

        if (!isSelfReactivation)
        {
            var isPrivileged = await IsPrivilegedAsync(executingUserId, cancellationToken);
            if (!isPrivileged)
            {
                return new Unauthorized();
            }
        }

        await using var transaction = await _db.Database.BeginTransactionAsync();

        _db.Remove(deactivation);

        await _db.SaveChangesAsync();

        await _auditService.LogAsync(
            userId,
            action: AuditAction.AccountReactivated,
            actorId: executingUserId,
            reason: reason
        );

        await transaction.CommitAsync();

        return new Success();
    }

    /// <inheritdoc />
    public Task<bool> IsSecurityStampCurrentAsync(Guid userId, Guid securityStamp, CancellationToken cancellationToken = default)
        => _db.Users.AnyAsync(u => u.Id == userId && u.SecurityStamp == securityStamp, cancellationToken);

    /// <inheritdoc />
    public async Task<Union4<Success, CannotDeletePrivilegedAccount, Unauthorized, NotFound>> DeleteAccountAsync(Guid executingUserId, Guid userId, string? reason = null, CancellationToken cancellationToken = default)
    {
        var isPrivileged = await IsPrivilegedAsync(executingUserId, cancellationToken);
        if (!isPrivileged)
        {
            return new Unauthorized();
        }

        var user = await _db.Users.Include(u => u.UserDeactivation).FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null) return new NotFound();

        if (user.Roles.Any(r => r is RoleType.Admin or RoleType.System))
        {
            return new CannotDeletePrivilegedAccount();
        }

        // TODO: Do more checks?

        await using var transaction = await _db.Database.BeginTransactionAsync();

        _db.Users.Remove(user);

        await _db.SaveChangesAsync();

        await transaction.CommitAsync();

        // The user's audit log goes with the account, so the deletion can only be recorded here.
        _logger.LogInformation("Account [{UserId}] deleted by [{ActorId}]", userId, executingUserId);

        await _redisPubService.SendAuthorityChanged(AuthorityChange.User(userId));

        // Only once the account is certainly gone: an account that survives a failed deletion keeps its image.
        // After the announcement, so that slow storage does not keep the account's connections open.
        if (user.AvatarId is Guid avatarId)
        {
            await DeleteAvatarOfDeletedAccountAsync(userId, avatarId);
        }

        return new Success();
    }

    /// <summary>
    /// Deletes the image of an account that no longer exists. The account is gone either way, so not being
    /// able to is only logged: the weekly cleanup of avatars no user points at deletes it later.
    /// </summary>
    private async Task DeleteAvatarOfDeletedAccountAsync(Guid userId, Guid avatarId)
    {
        if (!_avatarStorage.IsConfigured)
        {
            // Avatars were turned off after this one was uploaded. Nothing here can reach the bucket.
            _logger.LogError(
                "Account [{UserId}] was deleted and had an avatar, but no avatar storage is configured (OpenShock:Avatars:S3). Its image [{AvatarId}] stays in the bucket",
                userId, avatarId);
            return;
        }

        try
        {
            // Not cancelled with the request: the caller leaving must not leave the object behind.
            await _avatarStorage.DeleteAsync(userId, avatarId, CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to delete avatar [{AvatarId}] of deleted account [{UserId}]. The image stays in the bucket until the next cleanup", avatarId, userId);
        }
    }

    /// <inheritdoc />
    public async Task<Union3<Success, CannotDeletePrivilegedAccount, NotFound>> DeleteAutomationTokenWithAccountsAsync(Guid executingUserId, Guid automationTokenId, CancellationToken cancellationToken = default)
    {
        var token = await _db.AutomationTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == automationTokenId, cancellationToken);
        if (token is null) return new NotFound();

        await using var transaction = await _db.Database.BeginTransactionAsync();

        var createdUsers = await _db.Users
            .Where(u => u.CreatedByAutomationTokenId == automationTokenId)
            .Select(u => new { u.Id, u.Roles, u.AvatarId })
            .ToListAsync(cancellationToken);

        if (createdUsers.Any(u => PrivilegedRoles.Any(u.Roles))) return new CannotDeletePrivilegedAccount();

        var userIds = createdUsers.Select(u => u.Id).ToArray();

        // The DELETE checks the roles again, so an account that became privileged after it was read above is kept.
        await _db.Database.ExecuteSqlAsync(
            $"DELETE FROM users WHERE id = ANY({userIds}) AND NOT (roles && {PrivilegedRoles.All})", cancellationToken);

        // The foreign key is RESTRICT, so this delete fails while any account still references the token. That
        // is an account that is privileged, or one created or promoted since the read above. When it succeeds,
        // the accounts deleted with the token are exactly userIds.
        try
        {
            await _db.AutomationTokens.Where(t => t.Id == automationTokenId).ExecuteDeleteAsync();
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return new CannotDeletePrivilegedAccount();
        }

        await _auditService.LogAsync(
            executingUserId,
            action: AuditAction.AutomationTokenDeleted,
            actorId: executingUserId,
            metadata: new AutomationTokenDeletedMetadata(token.Id, token.Name, userIds.Length));

        await transaction.CommitAsync();

        // A deleted account's audit log is deleted with it, so this log line is the only lasting record.
        foreach (var userId in userIds)
        {
            _logger.LogInformation(
                "Deleted account {UserId} together with automation token {AutomationTokenId}",
                userId, token.Id);

            // Close the connections the account still had open.
            await _redisPubService.SendAuthorityChanged(AuthorityChange.User(userId));

            try
            {
                await _sessionService.DeleteSessionsByUserIdAsync(userId);
            }
            catch (Exception e)
            {
                // Not fatal. The account is gone, so its sessions cannot be used. They stay in Redis until they expire.
                _logger.LogWarning(e, "Failed to remove the sessions of deleted account {UserId}", userId);
            }
        }

        // Only once the accounts are certainly gone: accounts that survive a failed deletion keep their images.
        // After every announcement, so that slow storage does not keep the accounts' connections open.
        foreach (var createdUser in createdUsers)
        {
            if (createdUser.AvatarId is Guid avatarId)
            {
                await DeleteAvatarOfDeletedAccountAsync(createdUser.Id, avatarId);
            }
        }

        return new Success();
    }

    /// <inheritdoc/>
    public async Task<Union6<User, NotFound, AccountDeactivated, AccountNotActivated, AccountIsOAuthOnly, PendingSignupCredentials>> GetAccountByCredentialsAsync(string usernameOrEmail, string password,  CancellationToken cancellationToken)
    {
        var user = await _db.Users
            .AsNoTracking()
            .Include(u => u.UserDeactivation)
            .FirstOrDefaultAsync(x => x.Email == usernameOrEmail || x.Name == usernameOrEmail, cancellationToken);
        if (user is null)
        {
            // No account, but maybe a signup that was never completed.
            var pendingSignupId = await _signups.FindPendingSignupByCredentialsAsync(usernameOrEmail, password, cancellationToken);
            if (pendingSignupId is not null) return new PendingSignupCredentials(pendingSignupId.Value);

            return new NotFound();
        }
        
        if (user.PasswordHash is null)
        {
            await HashingUtils.VerifyPasswordFake();
            return new AccountIsOAuthOnly();
        }

        var passwordMatches = await CheckPassword(password, user);
        if (!passwordMatches)
        {
            return new NotFound();
        }
        
        if (user.UserDeactivation is not null)
        {
            return new AccountDeactivated();
        }

        if (user.ActivatedAt is null)
        {
            return new AccountNotActivated();
        }

        return user;
    }

    /// <inheritdoc />
    public async Task<Union3<Success, NotFound, SecretInvalid>> CheckPasswordResetExistsAsync(Guid passwordResetId, string secret,
        CancellationToken cancellationToken = default)
    {
        var validSince = DateTime.UtcNow - Duration.PasswordResetRequestLifetime;
        var reset = await _db.UserPasswordResets.FirstOrDefaultAsync(x =>
                x.Id == passwordResetId && x.UsedAt == null && x.CreatedAt >= validSince
                && x.SecurityStampAtCreate == x.User.SecurityStamp,
            cancellationToken: cancellationToken);

        if (reset is null) return new NotFound();

        var result = HashingUtils.VerifyToken(secret, reset.TokenHash);
        if (!result.Verified) return new SecretInvalid();

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union4<Success, TooManyPasswordResets, AccountDeactivated, NotFound>> CreatePasswordResetFlowAsync(string email, CancellationToken cancellationToken)
    {
        var validSince = DateTime.UtcNow - Duration.PasswordResetRequestLifetime;
        var user = await _db.Users
            .Where(x => x.Email == email)
            .Select(x => new
            {
                User = x,
                IsDeactivated = x.UserDeactivation != null,
                PasswordResetCount = x.PasswordResets.Count(y => y.UsedAt == null && y.CreatedAt >= validSince)
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (user is null) return new NotFound();
        if (user.IsDeactivated) return new AccountDeactivated();
        if (user.PasswordResetCount >= 3) return new TooManyPasswordResets();

        // The reset token is minted lazily by the outbox delivery job at send time (and re-minted on any
        // resend), so no usable reset link is ever stored. Here we only record the request and
        // durably enqueue the email.
        var passwordReset = new UserPasswordReset
        {
            UserId = user.User.Id,
            TokenHash = SeedTokenHash(),
            SecurityStampAtCreate = user.User.SecurityStamp
        };
        _db.UserPasswordResets.Add(passwordReset);
        _db.EmailOutbox.Add(EmailOutboxMessage.ForPasswordReset(passwordReset.Id, user.User.Id, user.User.Email, user.User.Name));
        await _db.SaveChangesAsync();
        await _redisPubService.NotifyEmailOutboxAsync(_logger);

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union4<Success, NotFound, AccountDeactivated, SecretInvalid>> CompletePasswordResetFlowAsync(Guid passwordResetId,
        string secret, string newPassword,
        CancellationToken cancellationToken)
    {
        var validSince = DateTime.UtcNow - Duration.PasswordResetRequestLifetime;

        var reset = await _db.UserPasswordResets
            .Select(x => new
            {
                Reset = x,
                IsDeactivated = x.User.UserDeactivation != null,
                UserSecurityStamp = x.User.SecurityStamp
            })
            .FirstOrDefaultAsync(x => x.Reset.Id == passwordResetId && x.Reset.UsedAt == null && x.Reset.CreatedAt >= validSince
                && x.Reset.SecurityStampAtCreate == x.UserSecurityStamp, cancellationToken);
        if (reset is null) return new NotFound();
        if (reset.IsDeactivated) return new AccountDeactivated();

        var result = HashingUtils.VerifyToken(secret, reset.Reset.TokenHash);
        if (!result.Verified) return new SecretInvalid();

        await using var transaction = await _db.Database.BeginTransactionAsync();

        // Race-safe consume + apply: only updates if SecurityStamp still matches the snapshot.
        // If a sibling reset (or a separate password/email change) completed since the read above,
        // the stamp has rotated and the predicate matches zero rows.
        var newPasswordHash = HashingUtils.HashPassword(newPassword);
        var newStamp = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        var userRows = await _db.Users
            .Where(u => u.Id == reset.Reset.UserId && u.SecurityStamp == reset.Reset.SecurityStampAtCreate)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, newPasswordHash)
                .SetProperty(u => u.SecurityStamp, newStamp));
        if (userRows == 0) return new NotFound();

        await _db.UserPasswordResets
            .Where(r => r.Id == reset.Reset.Id && r.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now));

        // OAuth links are kept, like API tokens: an account only exists once its address was verified by
        // whoever holds its credential, so every link on it was added by its owner.

        // Unauthenticated email-token flow proving control of the account, so the actor is the account itself.
        await _auditService.LogAsync(
            reset.Reset.UserId,
            action: AuditAction.PasswordChanged,
            actorId: reset.Reset.UserId
        );

        // Whoever was signed in with the old password is signed out. Sessions live in Redis, outside this
        // transaction, so they go first: if that fails nothing is committed and the link can be used again,
        // rather than the reset succeeding with the old sessions left alive and no way to retry.
        await _sessionService.DeleteSessionsByUserIdAsync(reset.Reset.UserId);

        await transaction.CommitAsync();

        // A sign-in with the old password may have slipped in between the two steps above.
        await SignOutAfterCredentialCommitAsync(reset.Reset.UserId);

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union2<Success, EmailTaken>> CheckEmailAvailability(string email,
        CancellationToken cancellationToken = default)
    {
        var isTaken = await _db.Users.AnyAsync(x => x.Email == email, cancellationToken: cancellationToken);
        if (isTaken) return new EmailTaken();

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union3<Success, UsernameTaken, UsernameError>> CheckUsernameAvailabilityAsync(string username,
        CancellationToken cancellationToken = default)
    {
        var validationResult = UsernameValidator.Validate(username);
        if (validationResult.Value is UsernameError usernameError)
            return usernameError;

        var isBlacklisted = await _db.UserNameBlacklists.Matching(username).AnyAsync(cancellationToken);
        if (isBlacklisted)
            return new UsernameTaken(); // Don't inform the user about when the blacklist is hit

        var isTaken = await _db.Users.AnyAsync(x => x.Name == username, cancellationToken: cancellationToken);
        if (isTaken) return new UsernameTaken();

        // A signup that is being completed right now has the name for the time being.
        var isReserved = await _signups.IsUsernameReservedAsync(username, cancellationToken);
        if (isReserved) return new UsernameTaken();

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union6<Success, UsernameTaken, UsernameError, RecentlyChanged, AccountDeactivated, NotFound>> ChangeUsernameAsync(Guid userId, string username, Guid? actorId, bool ignoreLimit = false, CancellationToken cancellationToken = default)
    {
        if (!ignoreLimit)
        {
            var cooldownSubtracted = DateTime.UtcNow.Subtract(Duration.NameChangeCooldown);
            var recentlyChanged = await _db.UserNameChanges.Where(x => x.UserId == userId && x.CreatedAt >= cooldownSubtracted).AnyAsync(cancellationToken);
            if (recentlyChanged)
            {
                return new RecentlyChanged();
            }
        }

        var availability = await CheckUsernameAvailabilityAsync(username, cancellationToken);
        switch (availability.Value)
        {
            case UsernameTaken taken: return taken;
            case UsernameError error: return error;
        }

        var user = await _db.Users.Include(u => u.UserDeactivation).FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null) return new NotFound();
        if (user.UserDeactivation is not null) return new AccountDeactivated();
        if (user.Name == username) return new Success(); // Unchanged

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        // The availability check above ran without the name locked, so a signup may have taken it since.
        // With it locked the answer holds until this transaction ends, and a signup cannot slip in between.
        var usernameLocked = await _signups.TryLockUsernameAsync(username, cancellationToken);
        if (!usernameLocked) return new UsernameTaken();

        var usernameReserved = await _signups.IsUsernameReservedAsync(username, cancellationToken);
        if (usernameReserved) return new UsernameTaken();

        var oldName = user.Name;

        user.Name = username;
        _db.UserNameChanges.Add(new UserNameChange
        {
            UserId = userId,
            OldName = oldName
        });

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another account took the name in the meantime; the unique index is the real arbiter.
            return new UsernameTaken();
        }

        await _auditService.LogAsync(
            userId,
            action: AuditAction.UsernameChanged,
            actorId: actorId ?? userId,
            metadata: new UsernameChangedMetadata(oldName, username)
        );

        await transaction.CommitAsync();

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union4<Success, EmailTaken, EmailInvalid, NotFound>>
        ChangeEmail(Guid userId, string email, Guid? actorId, CancellationToken cancellationToken = default)
    {
        // Lookups and uniqueness ignore case in the database. Addresses are still stored lowercased so
        // every account has one canonical form, which the Gravatar hash depends on.
        if (!EmailValidator.TryNormalizeAddress(email, out var normalized))
            return new EmailInvalid();
        email = normalized;

        var availability = await CheckEmailAvailability(email, cancellationToken);
        if (availability is EmailTaken)
            return new EmailTaken();

        var user = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
            return new NotFound();

        if (user.Email == email) return new Success(); // Unchanged

        var oldEmail = user.Email;

        await using var transaction = await _db.Database.BeginTransactionAsync();

        user.Email = email;
        // Outstanding reset and email-change rows carry the stamp they were created under, so rotating
        // it invalidates them here. Without this a pending email-change verification could later
        // overwrite the address an admin just set.
        user.SecurityStamp = Guid.CreateVersion7();

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another account claimed the address between the availability check and this write; the
            // unique index is the real arbiter, so report the conflict the signature declares.
            await transaction.RollbackAsync();
            return new EmailTaken();
        }

        await _auditService.LogAsync(
            userId,
            action: AuditAction.EmailChanged,
            actorId: actorId ?? userId,
            metadata: new EmailChangedMetadata(oldEmail, email)
        );

        await transaction.CommitAsync();

        return new Success();
    }


    /// <inheritdoc />
    public async Task<Union4<Success, AccountNotActivated, AccountDeactivated, NotFound>> ChangePasswordAsync(Guid userId, string newPassword, Guid? actorId, CancellationToken cancellationToken)
    {
        var user = await _db.Users.Include(u => u.UserDeactivation).FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null) return new NotFound();
        if (user.ActivatedAt is null) return new AccountNotActivated();
        if (user.UserDeactivation is not null) return new AccountDeactivated();

        await using var transaction = await _db.Database.BeginTransactionAsync();

        user.PasswordHash = HashingUtils.HashPassword(newPassword);
        user.SecurityStamp = Guid.CreateVersion7(); // Any outstanding reset/email-change row for this user has a stale SecurityStampAtCreate after this; predicate handles invalidation.

        await _db.SaveChangesAsync();

        await _auditService.LogAsync(
            userId,
            action: AuditAction.PasswordChanged,
            actorId: actorId ?? userId
        );

        // Whoever was signed in with the old password is signed out, the caller included. Sessions live in
        // Redis, outside this transaction, so they go first: if that fails nothing is committed and the
        // change can be tried again, rather than succeeding with the old sessions left alive.
        await _sessionService.DeleteSessionsByUserIdAsync(userId);

        await transaction.CommitAsync();

        // A sign-in with the old password may have slipped in between the two steps above.
        await SignOutAfterCredentialCommitAsync(userId);

        return new Success();
    }

    /// <summary>
    /// Signs the user out again once a new credential is committed. A sign-in checked against the old
    /// credential creates its session first and only then asks whether the security stamp is still current,
    /// so one that got a yes did so before the commit: its session already exists here and is removed. One
    /// that asks later gets a no and drops its own session.
    /// <para>
    /// The change is committed by now, so failing the request would report an error for a credential that
    /// did change: the sign-out is retried instead, and given up on loudly.
    /// </para>
    /// </summary>
    private async Task SignOutAfterCredentialCommitAsync(Guid userId)
    {
        const int signOutAttempts = 3;
        for (var attempt = 1; attempt <= signOutAttempts; attempt++)
        {
            try
            {
                await _sessionService.DeleteSessionsByUserIdAsync(userId);
                return;
            }
            catch (Exception ex) when (attempt < signOutAttempts)
            {
                _logger.LogWarning(ex, "Failed to re-check sessions after credential change for user ID: [{Id}], retrying", userId);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to re-check sessions after credential change for user ID: [{Id}]; a session created during the change may still be alive", userId);
            }
        }
    }

    /// <inheritdoc />
    public async Task<Union7<Success, EmailAlreadyInUse, EmailUnchanged, TooManyEmailChanges, AccountNotActivated, AccountDeactivated, NotFound>> CreateEmailChangeFlowAsync(Guid userId, string newEmail, Guid? actorId, CancellationToken cancellationToken)
    {
        var validSince = DateTime.UtcNow - Duration.EmailChangeRequestLifetime;

        var data = await _db.Users
            .Where(x => x.Id == userId)
            .Select(x => new
            {
                User = x,
                IsDeactivated = x.UserDeactivation != null,
                PendingCount = x.EmailChanges.Count(y => y.UsedAt == null && y.CreatedAt >= validSince)
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (data is null) return new NotFound();
        if (data.User.ActivatedAt is null) return new AccountNotActivated();
        if (data.IsDeactivated) return new AccountDeactivated();
        if (string.Equals(data.User.Email, newEmail, StringComparison.OrdinalIgnoreCase)) return new EmailUnchanged();
        if (data.PendingCount >= 3) return new TooManyEmailChanges();

        var emailBlacklisted = await _db.EmailProviderBlacklists.IsBlacklistedAsync(newEmail, cancellationToken);
        if (emailBlacklisted)
            return new EmailAlreadyInUse(); // Don't reveal blacklist hits

        var lowerCaseEmail = newEmail.ToLowerInvariant();
        var emailInUse = await _db.Users.AnyAsync(x => x.Email == lowerCaseEmail, cancellationToken);
        if (emailInUse)
            return new EmailAlreadyInUse();

        // The verification token is minted lazily by the outbox delivery job at send time, so no usable
        // verification link is ever stored.
        var emailChange = new UserEmailChange
        {
            UserId = data.User.Id,
            OldEmail = data.User.Email,
            NewEmail = lowerCaseEmail,
            TokenHash = SeedTokenHash(),
            SecurityStampAtCreate = data.User.SecurityStamp
        };
        
        await using (var transaction = await _db.Database.BeginTransactionAsync())
        {
            _db.UserEmailChanges.Add(emailChange);

            // Durably enqueue both emails: the verification link to the new address, and an informational
            // notice to the previous address so the legitimate owner sees the change request even if the
            // session/password used to start it was compromised. The outbox guarantees delivery with
            // retries; this replaces the previous best-effort inline sends. Committing the row even if
            // mail later fails is intentional - the request is durable and the delivery job keeps retrying.
            _db.EmailOutbox.Add(EmailOutboxMessage.ForEmailVerification(emailChange.Id, data.User.Id, lowerCaseEmail, data.User.Name));
            _db.EmailOutbox.Add(EmailOutboxMessage.ForEmailChangeNotice(lowerCaseEmail, data.User.Email, data.User.Name));

            await _db.SaveChangesAsync();

            await _auditService.LogAsync(
                userId,
                action: AuditAction.EmailChangeRequested,
                actorId: actorId ?? userId,
                metadata: new EmailChangeRequestedMetadata(newEmail)
            );

            await transaction.CommitAsync();
        }
        
        await _redisPubService.NotifyEmailOutboxAsync(_logger);

        return new Success();
    }

    public async Task<Union3<VerifyEmailSuccess, NotFound, EmailAlreadyInUse>> TryVerifyEmailAsync(string token, Guid userId, CancellationToken cancellationToken = default)
    {
        var hash = HashingUtils.HashToken(token);
        var validSince = DateTime.UtcNow - Duration.EmailChangeRequestLifetime;

        // Scoped to the signed-in user: the link goes to an address that is not the account's yet, so
        // whoever opens it may be a stranger being asked to vouch for someone else's account.
        var change = await _db.UserEmailChanges
            .Where(x => x.UserId == userId && x.TokenHash == hash && x.UsedAt == null && x.CreatedAt >= validSince
                && x.SecurityStampAtCreate == x.User.SecurityStamp
                && x.User.UserDeactivation == null && x.User.ActivatedAt != null)
            .Select(x => new
            {
                ChangeId = x.Id,
                x.UserId,
                // Use the email captured when the change was requested, not the user's current email,
                // which may have changed via another flow between request creation and verification.
                x.OldEmail,
                x.NewEmail,
                x.SecurityStampAtCreate
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (change is null) return new NotFound();

        await using var transaction = await _db.Database.BeginTransactionAsync();

        // Race-safe consume + apply: only updates if SecurityStamp still matches the snapshot, so
        // sibling email changes / password resets that completed since the read above cleanly lose.
        var newStamp = Guid.CreateVersion7();
        try
        {
            var userRows = await _db.Users
                .Where(u => u.Id == change.UserId && u.SecurityStamp == change.SecurityStampAtCreate)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.Email, change.NewEmail)
                    .SetProperty(u => u.SecurityStamp, newStamp));
            if (userRows == 0) return new NotFound();
        }
        catch (PostgresException ex) when (ex.IsUniqueViolation())
        {
            // A bulk update is not wrapped in a DbUpdateException the way SaveChanges wraps it.
            // Another account claimed this email between request creation and verification.
            // The pending row stays as-is (not marked used) so it can expire naturally.
            return new EmailAlreadyInUse();
        }

        var now = DateTime.UtcNow;
        await _db.UserEmailChanges
            .Where(c => c.Id == change.ChangeId && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now));

        await _auditService.LogAsync(
            change.UserId,
            action: AuditAction.EmailChanged,
            actorId: change.UserId,
            metadata: new EmailChangedMetadata(change.OldEmail, change.NewEmail)
        );

        await transaction.CommitAsync();

        return new VerifyEmailSuccess(change.UserId, change.OldEmail, change.NewEmail);
    }

    private async Task<bool> CheckPassword(string password, User user)
    {
        if (string.IsNullOrEmpty(user.PasswordHash))
        {
            return false;
        }
        
        var result = HashingUtils.VerifyPassword(password, user.PasswordHash);

        if (!result.Verified)
        {
            _logger.LogInformation("Failed to verify password for user ID: [{Id}]", user.Id);
            return false;
        }

        if (result.NeedsRehash)
        {
            // Re-hashing the same password to upgrade algorithms intentionally does not rotate
            // SecurityStamp, the credential value is unchanged, so outstanding reset / email-change
            // links for this user must continue to work.
            // Written directly: the user was read without tracking, so SaveChanges would write nothing.
            // Only while the hash is still the one that was verified, so a password changed since stays.
            _logger.LogInformation("Rehashing password for user ID: [{Id}]", user.Id);
            var verifiedHash = user.PasswordHash;
            var upgradedHash = HashingUtils.HashPassword(password);
            await _db.Users
                .Where(u => u.Id == user.Id && u.PasswordHash == verifiedHash)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.PasswordHash, upgradedHash));
        }

        return true;
    }
}
