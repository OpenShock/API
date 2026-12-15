using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Utils;
using OpenShock.Cron.Services.Email.Mailjet.Mail;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.Cron.Services.Email.Outbox;

/// <inheritdoc />
public sealed class EmailOutboxDispatcher : IEmailOutboxDispatcher
{
    private readonly IEmailService _emailService;
    private readonly FrontendOptions _frontendOptions;
    private readonly ILogger<EmailOutboxDispatcher> _logger;

    /// <summary>DI constructor.</summary>
    public EmailOutboxDispatcher(IEmailService emailService, FrontendOptions frontendOptions, ILogger<EmailOutboxDispatcher> logger)
    {
        _emailService = emailService;
        _frontendOptions = frontendOptions;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<EmailDispatchResult> SendAsync(EmailOutboxMessage message, OpenShockContext db, CancellationToken cancellationToken = default)
    {
        try
        {
            // Admin preview/test send: render the chosen type's template with placeholder data and a
            // dummy link, bypassing the request-row lookup and code minting entirely. Kept in front of
            // the normal switch so a preview can never touch or mutate a real request row.
            if (message.Payload.ContainsKey(EmailOutboxPayloadKeys.Preview))
            {
                return await SendPreview(message, cancellationToken);
            }

            return message.Type switch
            {
                EmailType.AccountActivation => await SendAccountActivation(message, db, cancellationToken),
                EmailType.PasswordReset => await SendPasswordReset(message, db, cancellationToken),
                EmailType.EmailVerification => await SendEmailVerification(message, db, cancellationToken),
                EmailType.EmailChangeNotice => await SendEmailChangeNotice(message, cancellationToken),
                _ => EmailDispatchResult.Permanent($"Unknown email type {message.Type}")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Unexpected failure (e.g. database hiccup while loading the request row). Treat as
            // transient so the message is retried rather than dropped.
            _logger.LogError(ex, "Unexpected error dispatching email outbox message {MessageId}", message.Id);
            return EmailDispatchResult.Transient(ex.Message);
        }
    }

    private async Task<EmailDispatchResult> SendAccountActivation(EmailOutboxMessage message, OpenShockContext db, CancellationToken ct)
    {
        if (!TryGetGuid(message, EmailOutboxPayloadKeys.PendingSignupId, out var pendingSignupId))
            return EmailDispatchResult.Permanent($"Payload missing {EmailOutboxPayloadKeys.PendingSignupId}");

        // The code is minted here and only its hash stored, so the queue never holds a usable one, and
        // each mail replaces the code of the one before it. A new code starts with all its attempts.
        // Waits for an attempt to enter the previous code that is in flight right now (it locks the row).
        // Only for a signup that can still be completed: one that expired is not mailed any more.
        var code = MailCode.Generate();
        var codeHash = MailCode.Hash(pendingSignupId, code);
        var now = DateTime.UtcNow;
        var createdSince = now - Duration.PendingSignupLifetime;
        var minted = await db.PendingSignups
            .Where(p => p.Id == pendingSignupId && p.CreatedAt >= createdSince)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.CodeHash, codeHash)
                .SetProperty(p => p.CodeSentAt, now)
                .SetProperty(p => p.FailedAttempts, 0), ct);
        if (minted == 0) return EmailDispatchResult.Skip("Pending signup no longer exists or has expired");

        return FromSend(await _emailService.ActivateAccount(ToContact(message), code, FlowLink("/activate", pendingSignupId, code), ct));
    }

    private async Task<EmailDispatchResult> SendPasswordReset(EmailOutboxMessage message, OpenShockContext db, CancellationToken ct)
    {
        if (!TryGetGuid(message, EmailOutboxPayloadKeys.PasswordResetId, out var resetId))
            return EmailDispatchResult.Permanent($"Payload missing {EmailOutboxPayloadKeys.PasswordResetId}");

        var reset = await db.UserPasswordResets
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.Id == resetId, ct);
        if (reset is null) return EmailDispatchResult.Skip("Password reset no longer exists");
        if (ValidatePending("Password reset", reset.UsedAt, reset.CreatedAt, Duration.PasswordResetRequestLifetime,
                reset.SecurityStampAtCreate, reset.User.SecurityStamp) is EmailDispatchResult resetSkip) return resetSkip;

        var code = await MintCodeAsync(db, reset.Id, h => reset.CodeHash = h, () => reset.FailedAttempts = 0, ct);
        return FromSend(await _emailService.PasswordReset(ToContact(message), code, FlowLink("/reset-password", reset.Id, code), ct));
    }

    private async Task<EmailDispatchResult> SendEmailVerification(EmailOutboxMessage message, OpenShockContext db, CancellationToken ct)
    {
        if (!TryGetGuid(message, EmailOutboxPayloadKeys.EmailChangeId, out var changeId))
            return EmailDispatchResult.Permanent($"Payload missing {EmailOutboxPayloadKeys.EmailChangeId}");

        var change = await db.UserEmailChanges
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.Id == changeId, ct);
        if (change is null) return EmailDispatchResult.Skip("Email change no longer exists");
        if (ValidatePending("Email change", change.UsedAt, change.CreatedAt, Duration.EmailChangeRequestLifetime,
                change.SecurityStampAtCreate, change.User.SecurityStamp) is EmailDispatchResult changeSkip) return changeSkip;

        var code = await MintCodeAsync(db, change.Id, h => change.CodeHash = h, () => change.FailedAttempts = 0, ct);
        return FromSend(await _emailService.VerifyEmail(ToContact(message), code, FlowLink("/verify-email", change.Id, code), ct));
    }

    private async Task<EmailDispatchResult> SendEmailChangeNotice(EmailOutboxMessage message, CancellationToken ct)
    {
        var newEmail = GetString(message, EmailOutboxPayloadKeys.NewEmail);
        if (string.IsNullOrEmpty(newEmail))
            return EmailDispatchResult.Permanent($"Payload missing {EmailOutboxPayloadKeys.NewEmail}");

        // No code: this is a pure informational notice to the previous address.
        return FromSend(await _emailService.EmailChangeNotice(ToContact(message), newEmail, ct));
    }

    /// <summary>
    /// Delivers an admin preview/test message (see <see cref="EmailOutboxMessage.ForPreview"/>): renders
    /// the chosen type's real template so an operator can confirm the provider works and see the actual
    /// layout, but with a placeholder code, link and address instead of real ones. Touches no request row
    /// and mints no code, so it is safe to send to any address.
    /// </summary>
    private async Task<EmailDispatchResult> SendPreview(EmailOutboxMessage message, CancellationToken ct)
    {
        var to = ToContact(message);
        var link = new Uri(_frontendOptions.BaseUrl, "/preview/example-link");
        const string code = MailCode.Example;

        return message.Type switch
        {
            EmailType.AccountActivation => FromSend(await _emailService.ActivateAccount(to, code, link, ct)),
            EmailType.PasswordReset => FromSend(await _emailService.PasswordReset(to, code, link, ct)),
            EmailType.EmailVerification => FromSend(await _emailService.VerifyEmail(to, code, link, ct)),
            EmailType.EmailChangeNotice => FromSend(await _emailService.EmailChangeNotice(to, "new-address@example.com", ct)),
            _ => EmailDispatchResult.Permanent($"Unknown email type {message.Type}")
        };
    }

    /// <summary>
    /// Mints a fresh code, applies its hash to the request row via <paramref name="applyHash"/> with a fresh
    /// set of attempts, and persists it before the email is sent so the mailed code always matches a stored
    /// hash. Returns the code to mail (never stored).
    /// </summary>
    private static async Task<string> MintCodeAsync(OpenShockContext db, Guid flowId, Action<string> applyHash, Action resetAttempts, CancellationToken ct)
    {
        var code = MailCode.Generate();
        applyHash(MailCode.Hash(flowId, code));
        resetAttempts();
        await db.SaveChangesAsync(ct);
        return code;
    }

    /// <summary>
    /// The link a mail carries to the frontend page for its flow. The id and the code go in the fragment,
    /// which browsers never send to a server, so they stay out of every log on the way. The page completes
    /// the flow when it is the browser that started it, and otherwise shows the code to enter there.
    /// </summary>
    private Uri FlowLink(string path, Guid flowId, string code)
        => new(_frontendOptions.BaseUrl, $"{path}#id={flowId}&code={code}");

    /// <summary>
    /// Shared validity check for a code-bearing request (password reset / email change): returns a
    /// Skip result if it has been used, has expired, or has been superseded by a newer credential
    /// change (security stamp rotated), otherwise null.
    /// </summary>
    private static EmailDispatchResult? ValidatePending(string what, DateTime? usedAt, DateTime createdAt, TimeSpan lifetime, Guid stampAtCreate, Guid currentStamp)
    {
        if (usedAt is not null) return EmailDispatchResult.Skip($"{what} already used");
        if (createdAt < DateTime.UtcNow - lifetime) return EmailDispatchResult.Skip($"{what} expired");
        if (stampAtCreate != currentStamp) return EmailDispatchResult.Skip($"{what} superseded by a newer credential change");
        return null;
    }

    private static EmailDispatchResult FromSend(EmailSendResult result) => result switch
    {
        EmailSendResult.Sent => EmailDispatchResult.Sent,
        EmailSendResult.TransientFailure => EmailDispatchResult.Transient("Provider reported a transient failure"),
        EmailSendResult.PermanentFailure => EmailDispatchResult.Permanent("Provider rejected the message"),
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, null)
    };

    private static Contact ToContact(EmailOutboxMessage message) => new(message.Recipient, message.RecipientName ?? message.Recipient);

    private static bool TryGetGuid(EmailOutboxMessage message, string key, out Guid value)
    {
        value = Guid.Empty;
        return message.Payload.TryGetValue(key, out var raw) && Guid.TryParse(raw, out value);
    }

    private static string? GetString(EmailOutboxMessage message, string key)
        => message.Payload.TryGetValue(key, out var raw) ? raw : null;
}
