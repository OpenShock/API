using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Results;
using OpenShock.Common.Services.Audit;
using OpenShock.Common.Services.AutomationTokens;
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
    private readonly IAutomationTokenService _automationTokens;
    private readonly MailOptions _mailOptions;
    private readonly ILogger<AccountService> _logger;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService">Used to notify the email outbox delivery job that mail was enqueued.</param>
    /// <param name="sessionService"></param>
    /// <param name="auditService"></param>
    /// <param name="automationTokens">The automation token this request carries, if any; an account it creates is linked to it.</param>
    /// <param name="mailOptions">Decides whether an activation code can ever reach the user.</param>
    /// <param name="logger"></param>
    public AccountService(OpenShockContext db, IRedisPubService redisPubService, ISessionService sessionService, IAuditService auditService, IAutomationTokenService automationTokens, MailOptions mailOptions, ILogger<AccountService> logger)
    {
        _db = db;
        _redisPubService = redisPubService;
        _sessionService = sessionService;
        _auditService =  auditService;
        _automationTokens = automationTokens;
        _mailOptions = mailOptions;
        _logger = logger;
    }

    /// <summary>
    /// Seeds a random token hash for a freshly created request row. The plaintext is discarded
    /// immediately: the email outbox delivery job mints the real token (and overwrites this hash) when it
    /// sends, so this value is never the one delivered. It exists only to keep the column populated.
    /// </summary>
    private static string SeedTokenHash()
        => HashingUtils.HashToken(CryptoUtils.RandomString(AuthConstants.GeneratedTokenLength));

    /// <summary>
    /// Best-effort nudge to the email outbox delivery job that a message was enqueued. Deliberately
    /// swallows failures: the outbox row is already committed, so a dropped notification only delays
    /// delivery to the next scheduled delivery sweep, and a transient Redis hiccup must not fail a request
    /// whose work already succeeded.
    /// </summary>
    private async Task NotifyEmailOutboxAsync()
    {
        try
        {
            await _redisPubService.SendEmailOutboxPending();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to notify the email outbox delivery job; delivery will fall back to the scheduled sweep");
        }
    }

    /// <summary>Most activation emails one signup, and one address, is sent per <see cref="Duration.ActivationResendWindow"/>.</summary>
    private const int MaxActivationEmailsPerWindow = 5;

    /// <summary>Most pending signups a sign-in looks at when no account matches what was typed.</summary>
    private const int MaxPendingSignupsCheckedOnLogin = 5;

    /// <summary>Name of the transaction lock that serializes queueing activation mail for one address.</summary>
    /// <param name="email">Lowercased address.</param>
    public static string ActivationEmailLockName(string email) => "activation-email:" + email;

    /// <summary>
    /// Whether <paramref name="email"/> has already been sent as many activation emails as an address gets
    /// per window, whichever signups they were for. A cap per signup alone does not protect an inbox:
    /// anyone can start any number of signups for an address, and each starts counting from zero.
    /// Counted on the outbox, which is never pruned, so it holds across instances and deleted signups.
    /// </summary>
    /// <remarks>
    /// Must be called inside the transaction that queues the mail. The count is only good until someone
    /// else queues mail for the address, so the address is locked from here to the end of that transaction:
    /// without it, concurrent requests could all read the same count and all queue.
    /// A request that finds the address locked is turned away as if the cap were reached, instead of
    /// waiting: another activation mail to that inbox is being queued this very moment.
    /// </remarks>
    /// <param name="email">Lowercased address.</param>
    /// <param name="cancellationToken"></param>
    private async Task<bool> IsActivationEmailCapReachedAsync(string email, CancellationToken cancellationToken)
    {
        if (!await _db.Database.TryLockForTransactionAsync(ActivationEmailLockName(email), cancellationToken))
            return true;

        return await CountActivationEmailsToAddressAsync(email, cancellationToken) >= MaxActivationEmailsPerWindow;
    }

    /// <summary>Activation emails queued for <paramref name="email"/> within the window, whichever signups they were for.</summary>
    private Task<int> CountActivationEmailsToAddressAsync(string email, CancellationToken cancellationToken)
    {
        var windowStart = DateTime.UtcNow - Duration.ActivationResendWindow;
        return _db.EmailOutbox.CountAsync(
            m => m.Recipient == email && m.Type == EmailType.AccountActivation && m.CreatedAt >= windowStart,
            cancellationToken);
    }

    /// <summary>When each activation email queued for one signup within the window was queued.</summary>
    private Task<List<DateTime>> GetActivationEmailTimesAsync(Guid pendingSignupId, CancellationToken cancellationToken)
    {
        var coalesceKey = EmailOutboxCoalesceKeys.AccountActivation(pendingSignupId);
        var windowStart = DateTime.UtcNow - Duration.ActivationResendWindow;
        return _db.EmailOutbox
            .Where(m => m.CoalesceKey == coalesceKey && m.CreatedAt >= windowStart)
            .Select(m => m.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Tells every instance the account may no longer be used, so its open connections are closed. Swallows
    /// failures: the change is already committed, the steps after it must still run, and a connection that
    /// misses the message is caught by its next periodic check.
    /// </summary>
    private async Task NotifyUserAuthRevokedAsync(Guid userId)
    {
        try
        {
            await _redisPubService.SendUserAuthRevoked(userId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to announce revoked access for user ID: [{Id}]; open connections close on their next check", userId);
        }
    }

    private async Task<bool> IsPrivilegedAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Queries over the role_type[] column cannot be translated, so the roles are checked here.
        var roles = await _db.Users.Where(u => u.Id == userId).Select(u => u.Roles).FirstOrDefaultAsync(cancellationToken);
        return roles is not null && roles.Any(r => r is RoleType.Staff or RoleType.Admin or RoleType.System);
    }

    private Task<bool> IsUserNameBlacklisted(string username, CancellationToken cancellationToken)
        => _db.UserNameBlacklists.Matching(username).AnyAsync(cancellationToken);

    private async Task<bool> IsEmailProviderBlacklisted(string email, CancellationToken cancellationToken)
    {
        if (!EmailValidator.TrySplitAddress(email, out _, out var domainSpan)) return false;
        var domain = domainSpan.ToString();
        return await _db.EmailProviderBlacklists.AnyAsync(e => e.Domain == domain, cancellationToken);
    }

    private Task<bool> IsEmailOrUsernameTakenAsync(string email, string username, CancellationToken cancellationToken)
        => _db.Users.AnyAsync(u => u.Email == email || u.Name == username, cancellationToken);

    /// <summary>Name of the transaction lock that serializes signups asking for one username.</summary>
    private static string SignupUsernameLockName(string username) => "signup-username:" + username.ToLowerInvariant();

    /// <summary>
    /// Whether a pending signup started within <see cref="Duration.PendingSignupUsernameReservation"/> has
    /// <paramref name="username"/>. Such a name is kept from other signups and from accounts changing their
    /// name, so whoever is entering their code does not lose the name while doing so. An older signup holds
    /// nothing: the name is open again, and the first signup to be completed with it gets it.
    /// </summary>
    private Task<bool> IsUsernameReservedAsync(string username, CancellationToken cancellationToken)
    {
        var reservedSince = DateTime.UtcNow - Duration.PendingSignupUsernameReservation;
        return _db.PendingSignups.AnyAsync(p => p.Username == username && p.CreatedAt >= reservedSince, cancellationToken);
    }

    /// <summary>
    /// <see cref="IsUsernameReservedAsync"/> for a signup that is about to take the name itself. Must be
    /// called inside the transaction that creates the signup or account: the name is locked from here to
    /// the end of it, so two signups asking for one free name at the same moment cannot both get it. One
    /// that finds the name locked is turned away as if it were reserved, which it is about to be.
    /// </summary>
    private async Task<bool> IsUsernameReservedForSignupAsync(string username, CancellationToken cancellationToken)
    {
        if (!await _db.Database.TryLockForTransactionAsync(SignupUsernameLockName(username), cancellationToken))
            return true;

        return await IsUsernameReservedAsync(username, cancellationToken);
    }

    /// <summary>Pending signups that can still be completed.</summary>
    private IQueryable<PendingSignup> LivePendingSignups()
    {
        var createdSince = DateTime.UtcNow - Duration.PendingSignupLifetime;
        return _db.PendingSignups.Where(p => p.CreatedAt >= createdSince);
    }

    /// <summary>
    /// Adds a pending signup and the mail carrying its code to the context. The caller saves and commits
    /// them together, and has checked <see cref="IsActivationEmailCapReachedAsync"/> in that transaction.
    /// </summary>
    private PendingSignup AddPendingSignup(string email, string username, string? passwordHash, string? oauthProvider, string? oauthExternalId, string? oauthDisplayName)
    {
        var pending = new PendingSignup
        {
            Id = Guid.CreateVersion7(),
            Email = email,
            Username = username,
            PasswordHash = passwordHash,
            OAuthProviderKey = oauthProvider,
            OAuthExternalId = oauthExternalId,
            OAuthDisplayName = oauthDisplayName?.Truncate(ApiHardLimits.OAuthDisplayNameMaxLength),
            // Replaced by the delivery job when it mails the code; nothing is accepted before that.
            CodeHash = SeedTokenHash(),
            CreatedByAutomationTokenId = _automationTokens.Current?.Id,
            CreatedAt = DateTime.UtcNow
        };

        _db.PendingSignups.Add(pending);
        _db.EmailOutbox.Add(EmailOutboxMessage.ForAccountActivation(pending.Id, email, username));

        return pending;
    }

    /// <summary>
    /// Adds an account, and the OAuth identity it signs in with if it has one, to the context. Activated
    /// from the start: an account is only created once its address is verified, or cannot be.
    /// </summary>
    private User AddAccount(Guid id, string email, string username, string? passwordHash, Guid? createdByAutomationTokenId,
        string? oauthProvider = null, string? oauthExternalId = null, string? oauthDisplayName = null)
    {
        var now = DateTime.UtcNow;
        var user = new User
        {
            Id = id,
            Name = username,
            Email = email,
            PasswordHash = passwordHash,
            CreatedAt = now,
            ActivatedAt = now,
            CreatedByAutomationTokenId = createdByAutomationTokenId
        };
        _db.Users.Add(user);

        if (oauthProvider is not null && oauthExternalId is not null)
        {
            _db.UserOAuthConnections.Add(new UserOAuthConnection
            {
                UserId = id,
                ProviderKey = oauthProvider,
                ExternalId = oauthExternalId,
                DisplayName = oauthDisplayName,
                CreatedAt = now
            });
        }

        return user;
    }

    /// <inheritdoc />
    public async Task<SignupResult> SignUpAsync(string email, string username, string password, CancellationToken cancellationToken = default)
    {
        email = email.ToLowerInvariant();

        if (await IsUserNameBlacklisted(username, cancellationToken) || await IsEmailProviderBlacklisted(email, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        if (await IsEmailOrUsernameTakenAsync(email, username, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        var passwordHash = HashingUtils.HashPassword(password);

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        if (await IsUsernameReservedForSignupAsync(username, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        // With mail disabled no code can reach the user, so the address cannot be verified by any means:
        // create the account right away rather than a signup that can never be completed.
        if (!_mailOptions.IsEnabled)
        {
            var user = AddAccount(Guid.CreateVersion7(), email, username, passwordHash, _automationTokens.Current?.Id);

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return new AccountWithEmailOrUsernameExists();
            }

            // An account an automation token creates must never exist without the audit entry for that
            // use, so the two commit together.
            await _automationTokens.RecordSignupAsync(user.Id);

            await transaction.CommitAsync(cancellationToken);

            return user;
        }

        // Past the cap the signup is turned away like a taken address: it would mail the inbox again.
        if (await IsActivationEmailCapReachedAsync(email, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        var pending = AddPendingSignup(email, username, passwordHash, oauthProvider: null, oauthExternalId: null, oauthDisplayName: null);

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await NotifyEmailOutboxAsync();

        return pending;
    }

    public Task<bool> IsEmailRegisteredAsync(string email, CancellationToken cancellationToken = default)
    {
        return _db.Users.AnyAsync(u => u.Email == email, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SignupResult> SignUpWithOAuthAsync(
        string email,
        string username,
        string provider,
        string providerAccountId,
        string? providerAccountName,
        bool isEmailTrusted,
        CancellationToken cancellationToken)
    {
        email = email.ToLowerInvariant();
        provider = provider.ToLowerInvariant();

        if (await IsUserNameBlacklisted(username, cancellationToken) || await IsEmailProviderBlacklisted(email, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        // With mail disabled no code can reach the user, so an address the provider did not verify cannot
        // be verified by any means; create the account right away rather than a dead signup.
        var createAccountNow = isEmailTrusted || !_mailOptions.IsEnabled;

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Fast uniqueness check (optimistic; race handled by unique constraints below)
            if (await IsEmailOrUsernameTakenAsync(email, username, cancellationToken))
                return new AccountWithEmailOrUsernameExists();

            // Starting over replaces whatever signup this identity left unfinished (typically one with a
            // mistyped address). Part of this transaction, so a refusal below leaves it as it was.
            await _db.PendingSignups
                .Where(p => p.OAuthProviderKey == provider && p.OAuthExternalId == providerAccountId)
                .ExecuteDeleteAsync(cancellationToken);

            // Checked after the identity's own signup is out of the way, so starting over keeps its name.
            if (await IsUsernameReservedForSignupAsync(username, cancellationToken))
                return new AccountWithEmailOrUsernameExists();

            if (!createAccountNow)
            {
                if (await IsActivationEmailCapReachedAsync(email, cancellationToken))
                    return new AccountWithEmailOrUsernameExists();

                var pending = AddPendingSignup(email, username, passwordHash: null, provider, providerAccountId, providerAccountName);

                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                await NotifyEmailOutboxAsync();

                return pending;
            }

            var user = AddAccount(Guid.CreateVersion7(), email, username, passwordHash: null, createdByAutomationTokenId: null,
                provider, providerAccountId, providerAccountName?.Truncate(ApiHardLimits.OAuthDisplayNameMaxLength));

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return user;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new AccountWithEmailOrUsernameExists();
        }
    }

    /// <inheritdoc />
    public Task<PendingSignup?> GetPendingSignupByOAuthIdentityAsync(string provider, string providerAccountId, CancellationToken cancellationToken = default)
    {
        provider = provider.ToLowerInvariant();

        return LivePendingSignups()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.OAuthProviderKey == provider && p.OAuthExternalId == providerAccountId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ActivationResult> ActivatePendingSignupAsync(Guid pendingSignupId, string code, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        // Everything below runs with the signup's row locked: attempts are counted one at a time, and the
        // delivery job, which replaces the code when it mails a new one, cannot do so halfway through.
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM pending_signups WHERE id = {pendingSignupId} FOR UPDATE", cancellationToken);

        var pending = await LivePendingSignups().FirstOrDefaultAsync(p => p.Id == pendingSignupId, cancellationToken);
        if (pending is null) return new NotFound();

        // No code mailed yet, the mailed one too old, or guessed at too often: a new one has to be requested.
        if (pending.CodeSentAt is null
            || pending.CodeSentAt < DateTime.UtcNow - Duration.ActivationCodeLifetime
            || pending.FailedAttempts >= AuthConstants.SignupCodeMaxAttempts)
        {
            return new ActivationCodeExpired();
        }

        var codeMatches = SignupCode.TryNormalize(code, out var normalizedCode) && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(SignupCode.Hash(pending.Id, normalizedCode)),
            Encoding.ASCII.GetBytes(pending.CodeHash));
        if (!codeMatches)
        {
            pending.FailedAttempts++;
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ActivationCodeInvalid(AuthConstants.SignupCodeMaxAttempts - pending.FailedAttempts);
        }

        // A pending signup reserves nothing, so someone else may have taken the address or the username
        // since. The signup is left as it is: nothing about it can be completed any more, and it expires.
        if (await IsEmailOrUsernameTakenAsync(pending.Email, pending.Username, cancellationToken))
            return new AccountWithEmailOrUsernameExists();

        var user = AddAccount(pending.Id, pending.Email, pending.Username, pending.PasswordHash, pending.CreatedByAutomationTokenId,
            pending.OAuthProviderKey, pending.OAuthExternalId, pending.OAuthDisplayName);

        _db.PendingSignups.Remove(pending);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Lost a race for the address, the username or the OAuth identity.
            return new AccountWithEmailOrUsernameExists();
        }

        // The address is taken now, so every other signup waiting on it can no longer be completed. One
        // that is being completed this very moment has its row locked and is waiting on the account just
        // inserted: it is skipped, since waiting for it in turn would deadlock, and it expires on its own.
        var email = pending.Email;
        await _db.Database.ExecuteSqlAsync($"""
            DELETE FROM pending_signups
            WHERE id IN (SELECT id FROM pending_signups WHERE email = {email} FOR UPDATE SKIP LOCKED)
            """, cancellationToken);

        // An account an automation token creates must never exist without the audit entry for that use,
        // so the two commit together. The token is the one the signup was started with, which this
        // request need not carry.
        if (pending.CreatedByAutomationTokenId is { } automationTokenId)
            await _automationTokens.RecordSignupAsync(user.Id, automationTokenId, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return user;
    }

    /// <inheritdoc />
    public async Task<PendingSignupStatus?> GetPendingSignupStatusAsync(Guid pendingSignupId, CancellationToken cancellationToken = default)
    {
        var pending = await LivePendingSignups()
            .AsNoTracking()
            .Where(p => p.Id == pendingSignupId)
            .Select(p => new { p.Email, p.Username })
            .FirstOrDefaultAsync(cancellationToken);
        if (pending is null) return null;

        // The same counts ResendActivationCodeAsync refuses on, read without its locks: this only tells a
        // frontend what to expect, the resend itself decides.
        var sentForSignup = await GetActivationEmailTimesAsync(pendingSignupId, cancellationToken);
        var sentToAddress = await CountActivationEmailsToAddressAsync(pending.Email, cancellationToken);

        var resendAvailableAt = sentForSignup.Count == 0 ? DateTime.UtcNow : sentForSignup.Max() + Duration.ActivationResendCooldown;
        var resendsRemaining = Math.Max(0, MaxActivationEmailsPerWindow - Math.Max(sentForSignup.Count, sentToAddress));

        return new PendingSignupStatus(pending.Email, pending.Username, resendAvailableAt, resendsRemaining);
    }

    /// <inheritdoc />
    public async Task<Union3<Success, TooManyActivationResends, NotFound>> ResendActivationCodeAsync(Guid pendingSignupId, CancellationToken cancellationToken = default)
    {
        // Without mail no code can be delivered (and no signup is ever left pending anyway).
        if (!_mailOptions.IsEnabled) return new NotFound();

        // Serialize resends per signup: lock its row for the whole check-then-enqueue, so concurrent
        // requests can't both pass the limit below. Released on commit/rollback.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM pending_signups WHERE id = {pendingSignupId} FOR UPDATE", cancellationToken);

        var pending = await LivePendingSignups()
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == pendingSignupId, cancellationToken);
        if (pending is null) return new NotFound();

        // Throttle on the outbox itself (it is never auto-pruned), so the limit holds across API instances
        // and restarts. The signup email counts towards it.
        var recent = await GetActivationEmailTimesAsync(pendingSignupId, cancellationToken);

        if (recent.Count >= MaxActivationEmailsPerWindow || recent.Any(createdAt => createdAt >= DateTime.UtcNow - Duration.ActivationResendCooldown))
            return new TooManyActivationResends();

        if (await IsActivationEmailCapReachedAsync(pending.Email, cancellationToken))
            return new TooManyActivationResends();

        _db.EmailOutbox.Add(EmailOutboxMessage.ForAccountActivation(pending.Id, pending.Email, pending.Username));
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Notify the outbox delivery job only after a successful commit.
        await NotifyEmailOutboxAsync();

        return new Success();
    }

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
    private async Task<Guid?> FindPendingSignupByCredentialsAsync(string usernameOrEmail, string password, CancellationToken cancellationToken)
    {
        var candidates = await LivePendingSignups()
            .AsNoTracking()
            .Where(p => p.PasswordHash != null && (p.Email == usernameOrEmail || p.Username == usernameOrEmail))
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new { p.Id, p.PasswordHash })
            .Take(MaxPendingSignupsCheckedOnLogin)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            await HashingUtils.VerifyPasswordFake();
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (HashingUtils.VerifyPassword(password, candidate.PasswordHash!).Verified) return candidate.Id;
        }

        return null;
    }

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

        await NotifyUserAuthRevokedAsync(userId);

        // Remove all login sessions
        await _sessionService.DeleteSessionsByUserIdAsync(userId);

        await RefreshOwnedDevicesAsync(userId, cancellationToken);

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

        await RefreshOwnedDevicesAsync(userId, cancellationToken);

        return new Success();
    }

    private async Task RefreshOwnedDevicesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var deviceIds = await _db.Devices.Where(x => x.OwnerId == userId).Select(x => x.Id).ToArrayAsync(cancellationToken);
        await Task.WhenAll(deviceIds.Select(_redisPubService.SendDeviceUpdate));
    }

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

        await NotifyUserAuthRevokedAsync(userId);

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
            var pendingSignupId = await FindPendingSignupByCredentialsAsync(usernameOrEmail, password, cancellationToken);
            if (pendingSignupId is not null) return new PendingSignupCredentials(pendingSignupId.Value);

            return new NotFound();
        }
        
        if (user.PasswordHash is null)
        {
            await HashingUtils.VerifyPasswordFake();
            return new AccountIsOAuthOnly();
        }

        if (!await CheckPassword(password, user))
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
        await NotifyEmailOutboxAsync();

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

        // A sign-in with the old password may have slipped in between the two steps above. The reset is
        // committed and its link used up, so failing the request here would report an error for a password
        // that did change, with nothing left to retry: try the sign-out again instead, and give up loudly.
        const int signOutAttempts = 3;
        for (var attempt = 1; attempt <= signOutAttempts; attempt++)
        {
            try
            {
                await _sessionService.DeleteSessionsByUserIdAsync(reset.Reset.UserId);
                break;
            }
            catch (Exception ex) when (attempt < signOutAttempts)
            {
                _logger.LogWarning(ex, "Failed to re-check sessions after password reset for user ID: [{Id}], retrying", reset.Reset.UserId);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to re-check sessions after password reset for user ID: [{Id}]; a session created during the reset may still be alive", reset.Reset.UserId);
            }
        }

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

        if (await IsUserNameBlacklisted(username, cancellationToken))
            return new UsernameTaken(); // Don't inform the user about when the blacklist is hit

        var isTaken = await _db.Users.AnyAsync(x => x.Name == username, cancellationToken: cancellationToken);
        if (isTaken) return new UsernameTaken();

        // A signup that is being completed right now has the name for the time being.
        if (await IsUsernameReservedAsync(username, cancellationToken)) return new UsernameTaken();

        return new Success();
    }

    /// <inheritdoc />
    public async Task<Union6<Success, UsernameTaken, UsernameError, RecentlyChanged, AccountDeactivated, NotFound>> ChangeUsernameAsync(Guid userId, string username, Guid? actorId, bool ignoreLimit = false, CancellationToken cancellationToken = default)
    {
        if (!ignoreLimit)
        {
            var cooldownSubtracted = DateTime.UtcNow.Subtract(Duration.NameChangeCooldown);
            if (await _db.UserNameChanges.Where(x => x.UserId == userId && x.CreatedAt >= cooldownSubtracted).AnyAsync(cancellationToken))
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

        await using var transaction = await _db.Database.BeginTransactionAsync();

        var oldName = user.Name;

        user.Name = username;
        await _db.SaveChangesAsync();

        _db.UserNameChanges.Add(new UserNameChange
        {
            UserId = userId,
            OldName = oldName
        });

        await _db.SaveChangesAsync();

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
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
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

        await transaction.CommitAsync();

        return new Success();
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

        if (await IsEmailProviderBlacklisted(newEmail, cancellationToken))
            return new EmailAlreadyInUse(); // Don't reveal blacklist hits

        var lowerCaseEmail = newEmail.ToLowerInvariant();
        if (await _db.Users.AnyAsync(x => x.Email == lowerCaseEmail, cancellationToken))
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
        
        await NotifyEmailOutboxAsync();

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
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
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
            _logger.LogInformation("Rehashing password for user ID: [{Id}]", user.Id);
            user.PasswordHash = HashingUtils.HashPassword(password);
            await _db.SaveChangesAsync();
        }

        return true;
    }
}
