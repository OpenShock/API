using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Services.Account;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Results;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Utils;

namespace OpenShock.API.Services.Signup;

/// <summary>
/// Default implementation of <see cref="ISignupService"/>
/// </summary>
public sealed class SignupService : ISignupService
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _redisPubService;
    private readonly IAutomationTokenService _automationTokens;
    private readonly MailOptions _mailOptions;
    private readonly ILogger<SignupService> _logger;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService">Used to notify the email outbox delivery job that mail was enqueued.</param>
    /// <param name="automationTokens">The automation token this request carries, if any; an account it creates is linked to it.</param>
    /// <param name="mailOptions">Decides whether an activation code can ever reach the user.</param>
    /// <param name="logger"></param>
    public SignupService(OpenShockContext db, IRedisPubService redisPubService, IAutomationTokenService automationTokens, MailOptions mailOptions, ILogger<SignupService> logger)
    {
        _db = db;
        _redisPubService = redisPubService;
        _automationTokens = automationTokens;
        _mailOptions = mailOptions;
        _logger = logger;
    }

    /// <summary>Name of the transaction lock that serializes queueing activation mail for one address.</summary>
    /// <param name="email">Lowercased address.</param>
    public static string ActivationEmailLockName(string email) => "activation-email:" + email;

    /// <summary>Name of the transaction lock that serializes everyone taking one username.</summary>
    private static string UsernameLockName(string username) => "signup-username:" + username;

    /// <inheritdoc />
    public async Task<SignupResult> SignUpAsync(string email, string username, string password, CancellationToken cancellationToken = default)
    {
        email = email.ToLowerInvariant();

        var blacklisted = await IsBlacklistedAsync(email, username, cancellationToken);
        if (blacklisted)
            return Refuse("blacklisted");

        // Before the password is hashed, which is the expensive part. Checked again once the name is locked.
        var taken = await IsEmailOrUsernameTakenAsync(email, username, cancellationToken);
        if (taken)
            return Refuse("an account has the address or the username");

        var passwordHash = HashingUtils.HashPassword(password);

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        var conflict = await FindConflictAsync(email, username, cancellationToken);
        if (conflict is not null)
            return Refuse(conflict);

        // With mail disabled no code can reach the user, so the address cannot be verified by any means:
        // create the account right away rather than a signup that can never be completed.
        if (!_mailOptions.IsEnabled)
        {
            var user = AddAccount(Guid.CreateVersion7(), email, username, passwordHash, _automationTokens.Current?.Id);

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                return Refuse("lost a race for the address or the username");
            }

            // An account an automation token creates must never exist without the audit entry for that
            // use, so the two commit together.
            await _automationTokens.RecordSignupAsync(user.Id);

            await transaction.CommitAsync(cancellationToken);

            return user;
        }

        var capReached = await IsActivationEmailCapReachedAsync(email, cancellationToken);
        if (capReached)
            return new TooManyActivationEmails();

        var pending = AddPendingSignup(email, username, passwordHash, _automationTokens.Current?.Id);

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await _redisPubService.NotifyEmailOutboxAsync(_logger);

        return pending;
    }

    /// <inheritdoc />
    public async Task<SignupResult> SignUpWithOAuthAsync(
        string email,
        string username,
        string provider,
        string providerAccountId,
        string? providerAccountName,
        bool isEmailTrusted,
        CancellationToken cancellationToken = default)
    {
        email = email.ToLowerInvariant();
        provider = provider.ToLowerInvariant();
        providerAccountName = providerAccountName?.Truncate(ApiHardLimits.OAuthDisplayNameMaxLength);

        var blacklisted = await IsBlacklistedAsync(email, username, cancellationToken);
        if (blacklisted)
            return Refuse("blacklisted");

        // With mail disabled no code can reach the user, so an address the provider did not verify cannot
        // be verified by any means; create the account right away rather than a dead signup.
        var createAccountNow = isEmailTrusted || !_mailOptions.IsEnabled;

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Starting over replaces whatever signup this identity left unfinished (typically one with a
            // mistyped address). Part of this transaction, so a refusal below leaves it as it was. Out of
            // the way before the name is checked, so starting over keeps its name.
            await _db.PendingSignups
                .Where(p => p.OAuthProviderKey == provider && p.OAuthExternalId == providerAccountId)
                .ExecuteDeleteAsync(cancellationToken);

            var conflict = await FindConflictAsync(email, username, cancellationToken);
            if (conflict is not null)
                return Refuse(conflict);

            // An OAuth signup is never linked to an automation token: the provider round trip is not
            // something a token drives.
            if (!createAccountNow)
            {
                var capReached = await IsActivationEmailCapReachedAsync(email, cancellationToken);
                if (capReached)
                    return new TooManyActivationEmails();

                var pending = AddPendingSignup(email, username, passwordHash: null, createdByAutomationTokenId: null, provider, providerAccountId, providerAccountName);

                await _db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                await _redisPubService.NotifyEmailOutboxAsync(_logger);

                return pending;
            }

            var user = AddAccount(Guid.CreateVersion7(), email, username, passwordHash: null, createdByAutomationTokenId: null, provider, providerAccountId, providerAccountName);

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return user;
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            return Refuse("lost a race for the address, the username or the OAuth identity");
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
    public async Task<Guid?> FindPendingSignupByCredentialsAsync(string usernameOrEmail, string password, CancellationToken cancellationToken = default)
    {
        var candidates = await LivePendingSignups()
            .AsNoTracking()
            .Where(p => p.PasswordHash != null && (p.Email == usernameOrEmail || p.Username == usernameOrEmail))
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new { p.Id, p.PasswordHash })
            .Take(SignupConstants.MaxPendingSignupsCheckedOnLogin)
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
    public async Task<ActivationResult> ActivatePendingSignupAsync(Guid pendingSignupId, string code, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        // Everything below runs with the signup's row locked: attempts are counted one at a time, and the
        // delivery job, which replaces the code when it mails a new one, cannot do so halfway through.
        var pending = await LockLivePendingSignupAsync(pendingSignupId, cancellationToken);
        if (pending is null) return new NotFound();

        // No code mailed yet, the mailed one too old, or guessed at too often: a new one has to be requested.
        if (pending.CodeSentAt is null || !IsCodeUsable(pending))
            return new ActivationCodeExpired();

        var codeMatches = MailCode.Matches(pending.Id, code, pending.CodeHash);
        if (!codeMatches)
        {
            pending.FailedAttempts++;
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new ActivationCodeInvalid(MailCode.MaxAttempts - pending.FailedAttempts);
        }

        _db.PendingSignups.Remove(pending);

        // A pending signup reserves nothing, so someone else may have taken the address or the username
        // since. Nothing about the signup can be completed any more, so it goes.
        var taken = await IsEmailOrUsernameTakenAsync(pending.Email, pending.Username, cancellationToken);
        if (taken)
        {
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return Refuse("the address or the username was taken while the signup was pending");
        }

        var user = AddAccount(pending.Id, pending.Email, pending.Username, pending.PasswordHash, pending.CreatedByAutomationTokenId,
            pending.OAuthProviderKey, pending.OAuthExternalId, pending.OAuthDisplayName);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Lost a race for the address, the username or the OAuth identity. The failed insert took the
            // transaction with it, so the signup is deleted outside of it.
            await transaction.RollbackAsync(cancellationToken);
            _db.ChangeTracker.Clear();
            await _db.PendingSignups.Where(p => p.Id == pendingSignupId).ExecuteDeleteAsync(cancellationToken);

            return Refuse("lost a race for the address, the username or the OAuth identity while activating");
        }

        // The address is taken now, so every other signup waiting on it can no longer be completed. One
        // that is being completed this very moment has its row locked and is waiting on the account just
        // inserted: it is skipped, since waiting for it in turn would deadlock, and it deletes itself
        // when it loses.
        var email = pending.Email;
        await _db.Database.ExecuteSqlAsync($"""
            DELETE FROM pending_signups
            WHERE id IN (SELECT id FROM pending_signups WHERE email = {email} FOR UPDATE SKIP LOCKED)
            """, cancellationToken);

        // An account an automation token creates must never exist without the audit entry for that use,
        // so the two commit together. The token is the one the signup was started with, which this
        // request need not carry.
        if (pending.CreatedByAutomationTokenId is Guid automationTokenId)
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
        var resendsRemaining = Math.Max(0, SignupConstants.MaxActivationEmailsPerWindow - Math.Max(sentForSignup.Count, sentToAddress));

        return new PendingSignupStatus(pending.Email, pending.Username, resendAvailableAt, resendsRemaining);
    }

    /// <inheritdoc />
    public async Task<Union3<Success, TooManyActivationEmails, NotFound>> ResendActivationCodeAsync(Guid pendingSignupId, bool onlyIfNoUsableCode = false, CancellationToken cancellationToken = default)
    {
        // Without mail no code can be delivered (and no signup is ever left pending anyway).
        if (!_mailOptions.IsEnabled) return new NotFound();

        // Serialize resends per signup: its row is locked for the whole check-then-enqueue, so concurrent
        // requests can't both pass the limit below. Released on commit/rollback.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        var pending = await LockLivePendingSignupAsync(pendingSignupId, cancellationToken);
        if (pending is null) return new NotFound();

        if (onlyIfNoUsableCode && (pending.CodeSentAt is null || IsCodeUsable(pending)))
            return new Success();

        // Throttle on the outbox itself (it is never auto-pruned), so the limit holds across API instances
        // and restarts. The signup email counts towards it.
        var recent = await GetActivationEmailTimesAsync(pendingSignupId, cancellationToken);

        if (recent.Count >= SignupConstants.MaxActivationEmailsPerWindow || recent.Any(createdAt => createdAt >= DateTime.UtcNow - Duration.ActivationResendCooldown))
            return new TooManyActivationEmails();

        var capReached = await IsActivationEmailCapReachedAsync(pending.Email, cancellationToken);
        if (capReached)
            return new TooManyActivationEmails();

        _db.EmailOutbox.Add(EmailOutboxMessage.ForAccountActivation(pending.Id, pending.Email, pending.Username));
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Notify the outbox delivery job only after a successful commit.
        await _redisPubService.NotifyEmailOutboxAsync(_logger);

        return new Success();
    }

    /// <inheritdoc />
    public Task<bool> IsUsernameReservedAsync(string username, CancellationToken cancellationToken = default)
    {
        var reservedSince = DateTime.UtcNow - Duration.PendingSignupUsernameReservation;
        return _db.PendingSignups.AnyAsync(p => p.Username == username && p.CreatedAt >= reservedSince, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> TryLockUsernameAsync(string username, CancellationToken cancellationToken = default)
        => _db.Database.TryLockForTransactionAsync(UsernameLockName(username), cancellationToken);

    /// <summary>
    /// Why <paramref name="email"/> and <paramref name="username"/> cannot be signed up with, or null when
    /// they can. Must be called inside the transaction that creates the signup or account: the name is
    /// locked from here to the end of it, so two signups asking for one free name at the same moment
    /// cannot both get it, and an account cannot be renamed to it in between.
    /// </summary>
    private async Task<string?> FindConflictAsync(string email, string username, CancellationToken cancellationToken)
    {
        var usernameLocked = await TryLockUsernameAsync(username, cancellationToken);
        if (!usernameLocked)
            return "the username is being taken right now";

        var reserved = await IsUsernameReservedAsync(username, cancellationToken);
        if (reserved)
            return "a recent signup has the username";

        var taken = await IsEmailOrUsernameTakenAsync(email, username, cancellationToken);
        if (taken)
            return "an account has the address or the username";

        return null;
    }

    /// <summary>
    /// Turns a signup away. Callers are told the same thing whatever the reason, so the reason is logged:
    /// without it nobody can tell a taken name from a blacklist hit.
    /// </summary>
    private AccountWithEmailOrUsernameExists Refuse(string reason)
    {
        _logger.LogInformation("Signup refused: {Reason}", reason);
        return new AccountWithEmailOrUsernameExists();
    }

    private async Task<bool> IsBlacklistedAsync(string email, string username, CancellationToken cancellationToken)
    {
        var usernameBlacklisted = await _db.UserNameBlacklists.Matching(username).AnyAsync(cancellationToken);
        if (usernameBlacklisted) return true;

        return await _db.EmailProviderBlacklists.IsBlacklistedAsync(email, cancellationToken);
    }

    private Task<bool> IsEmailOrUsernameTakenAsync(string email, string username, CancellationToken cancellationToken)
        => _db.Users.AnyAsync(u => u.Email == email || u.Name == username, cancellationToken);

    /// <summary>Whether the code last mailed for a signup is young enough and has attempts left.</summary>
    private static bool IsCodeUsable(PendingSignup pending)
        => pending.CodeSentAt >= DateTime.UtcNow - Duration.ActivationCodeLifetime
            && pending.FailedAttempts < MailCode.MaxAttempts;

    /// <summary>Pending signups that can still be completed.</summary>
    private IQueryable<PendingSignup> LivePendingSignups()
    {
        var createdSince = DateTime.UtcNow - Duration.PendingSignupLifetime;
        return _db.PendingSignups.Where(p => p.CreatedAt >= createdSince);
    }

    /// <summary>
    /// Loads a pending signup that can still be completed and locks its row until the current transaction
    /// ends. Waits for whoever holds the row. Null when there is no such signup (any more).
    /// </summary>
    private async Task<PendingSignup?> LockLivePendingSignupAsync(Guid pendingSignupId, CancellationToken cancellationToken)
    {
        var pending = await _db.PendingSignups.FindForUpdateAsync(pendingSignupId, cancellationToken);
        if (pending is null || pending.CreatedAt < DateTime.UtcNow - Duration.PendingSignupLifetime) return null;

        return pending;
    }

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
        var locked = await _db.Database.TryLockForTransactionAsync(ActivationEmailLockName(email), cancellationToken);
        if (!locked)
            return true;

        return await CountActivationEmailsToAddressAsync(email, cancellationToken) >= SignupConstants.MaxActivationEmailsPerWindow;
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
    /// Adds a pending signup and the mail carrying its code to the context. The caller saves and commits
    /// them together, and has checked <see cref="IsActivationEmailCapReachedAsync"/> in that transaction.
    /// </summary>
    private PendingSignup AddPendingSignup(string email, string username, string? passwordHash, Guid? createdByAutomationTokenId,
        string? oauthProvider = null, string? oauthExternalId = null, string? oauthDisplayName = null)
    {
        var id = Guid.CreateVersion7();
        var pending = new PendingSignup
        {
            Id = id,
            Email = email,
            Username = username,
            PasswordHash = passwordHash,
            OAuthProviderKey = oauthProvider,
            OAuthExternalId = oauthExternalId,
            OAuthDisplayName = oauthDisplayName,
            // The hash of a code nobody was told. The delivery job replaces it when it mails the real one,
            // and nothing is accepted before that.
            CodeHash = MailCode.Hash(id, MailCode.Generate()),
            CreatedByAutomationTokenId = createdByAutomationTokenId,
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
}
