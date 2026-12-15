using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using OpenShock.Cron.Options;
using OpenShock.Cron.Services.Email.Mailjet.Mail;
using Contact = OpenShock.Cron.Services.Email.Mailjet.Mail.Contact;

namespace OpenShock.Cron.Services.Email.AmazonSes;

public sealed class AmazonSesEmailService : IEmailService
{
    private const string Charset = "UTF-8";

    private readonly IAmazonSimpleEmailServiceV2 _ses;
    private readonly EmailServiceTemplates _templates;
    private readonly AmazonSesOptions _options;
    private readonly string _sender;
    private readonly ILogger<AmazonSesEmailService> _logger;

    public AmazonSesEmailService(
            IAmazonSimpleEmailServiceV2 ses,
            EmailServiceTemplates templates,
            AmazonSesOptions options,
            MailSenderContact sender,
            ILogger<AmazonSesEmailService> logger
        )
    {
        _ses = ses;
        _templates = templates;
        _options = options;
        _sender = sender.ToMailAddress().ToString(true);
        _logger = logger;
    }

    public Task<EmailSendResult> ActivateAccount(Contact to, string activationCode, Uri activationLink, CancellationToken cancellationToken = default)
        => SendMail(to, _templates.AccountActivation, new { To = to, ActivationCode = activationCode, ActivationLink = activationLink }, cancellationToken);

    /// <inheritdoc />
    public Task<EmailSendResult> PasswordReset(Contact to, string resetCode, Uri resetLink, CancellationToken cancellationToken = default)
        => SendMail(to, _templates.PasswordReset, new { To = to, ResetCode = resetCode, ResetLink = resetLink }, cancellationToken);

    /// <inheritdoc />
    public Task<EmailSendResult> VerifyEmail(Contact to, string verificationCode, Uri verificationLink, CancellationToken cancellationToken = default)
        => SendMail(to, _templates.EmailVerification, new { To = to, VerifyCode = verificationCode, VerifyLink = verificationLink }, cancellationToken);

    /// <inheritdoc />
    public Task<EmailSendResult> EmailChangeNotice(Contact to, string newEmail, CancellationToken cancellationToken = default)
        => SendMail(to, _templates.EmailChangeNotice, new { To = to, NewEmail = newEmail }, cancellationToken);

    private async Task<EmailSendResult> SendMail(Contact to, EmailTemplate template, object data, CancellationToken cancellationToken)
    {
        var (subject, htmlBody) = await template.RenderAsync(data);

        var request = new SendEmailRequest
        {
            FromEmailAddress = _sender,
            Destination = new Destination { ToAddresses = [to.ToMailAddress().ToString(true)] },
            Content = new EmailContent
            {
                Simple = new Message
                {
                    Subject = new Content { Data = subject, Charset = Charset },
                    Body = new Body { Html = new Content { Data = htmlBody, Charset = Charset } }
                }
            },
            ConfigurationSetName = string.IsNullOrEmpty(_options.ConfigurationSet) ? null : _options.ConfigurationSet
        };

        try
        {
            var response = await _ses.SendEmailAsync(request, cancellationToken);
            _logger.LogDebug("Sent email, SES message id {MessageId}", response.MessageId);
            return EmailSendResult.Sent;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var result = Classify(ex);
            // Don't log the recipient address - the outbox row (keyed by message id) already records it.
            _logger.LogError(ex, "Amazon SES send failed ({Result})", result);
            return result;
        }
    }

    public static EmailSendResult Classify(Exception ex) => ex switch
    {
        MessageRejectedException or BadRequestException => EmailSendResult.PermanentFailure,
        // Throttling, quota, paused sending, unverified identities and credential problems can all be
        // fixed without touching the message; the retry budget bounds how long they keep being attempted.
        _ => EmailSendResult.TransientFailure
    };
}
