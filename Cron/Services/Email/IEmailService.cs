using OpenShock.Cron.Services.Email.Mailjet.Mail;

namespace OpenShock.Cron.Services.Email;

/// <summary>
/// Low-level email provider abstraction: renders a template and hands the message to the provider.
/// Implementations return an <see cref="EmailSendResult"/> instead of throwing, so the email outbox
/// consumer (the only caller) can classify failures and decide whether to retry. Callers must not
/// invoke this directly to send transactional mail - enqueue an
/// <see cref="OpenShock.Common.OpenShockDb.EmailOutboxMessage"/> instead so the send is durable.
/// </summary>
public interface IEmailService
{
    /// <summary>
    /// When a user signs up we send this email with the code that completes the signup. It has to be
    /// entered in a browser that holds the signup. The link completes the signup when opened in that
    /// browser, and only shows the code anywhere else, so whoever merely receives the mail cannot use it.
    /// </summary>
    /// <param name="to"></param>
    /// <param name="activationCode"></param>
    /// <param name="activationLink"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>The outcome of the send attempt.</returns>
    public Task<EmailSendResult> ActivateAccount(Contact to, string activationCode, Uri activationLink, CancellationToken cancellationToken = default);

    /// <summary>
    /// Send a password reset email. The code is entered in the browser that asked for the reset; the link
    /// opens the reset there right away, and anywhere else shows the code with a choice to reset there instead.
    /// </summary>
    /// <param name="to"></param>
    /// <param name="resetCode"></param>
    /// <param name="resetLink"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>The outcome of the send attempt.</returns>
    public Task<EmailSendResult> PasswordReset(Contact to, string resetCode, Uri resetLink, CancellationToken cancellationToken = default);

    /// <summary>
    /// When a user changes their email, we send this email to the new address to let them verify it. The
    /// code is entered while signed in to the account; the link confirms the change right away in the
    /// browser that asked for it, and shows the code anywhere else.
    /// </summary>
    /// <param name="to"></param>
    /// <param name="verificationCode"></param>
    /// <param name="verificationLink"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>The outcome of the send attempt.</returns>
    public Task<EmailSendResult> VerifyEmail(Contact to, string verificationCode, Uri verificationLink, CancellationToken cancellationToken = default);

    /// <summary>
    /// Informational notice sent to the user's previous email address when an email change is
    /// initiated. Contains no action link — its only purpose is to alert the legitimate owner
    /// of the address that a change request was started, in case the account was compromised.
    /// </summary>
    /// <param name="to">The old email address being notified.</param>
    /// <param name="newEmail">The new email address that was requested.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The outcome of the send attempt.</returns>
    public Task<EmailSendResult> EmailChangeNotice(Contact to, string newEmail, CancellationToken cancellationToken = default);
}
