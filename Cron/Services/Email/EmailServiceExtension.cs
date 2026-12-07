using OpenShock.Common.Extensions;
using OpenShock.Common.Options;
using OpenShock.Cron.Options;
using OpenShock.Cron.Services.Email.AmazonSes;
using OpenShock.Cron.Services.Email.Mailjet;
using OpenShock.Cron.Services.Email.Outbox;
using OpenShock.Cron.Services.Email.Smtp;

namespace OpenShock.Cron.Services.Email;

public static class EmailServiceExtension
{
    public static async Task<WebApplicationBuilder> AddEmailService(this WebApplicationBuilder builder)
    {
        var mailOptions = builder.RegisterMailOptions();

        // The outbox dispatcher delivers all transactional email regardless of provider; even with mail
        // disabled the delivery job still runs and marks messages terminal (no-op provider). Delivery is
        // driven through Hangfire (a recurring sweep job, auto-registered via [CronJob]; plus the
        // notification listener that enqueues it on demand) - there is no background polling loop.
        builder.Services.AddSingleton<IEmailOutboxDispatcher, EmailOutboxDispatcher>();
        builder.Services.AddHostedService<EmailOutboxNotificationListener>();

        if (mailOptions.Type == MailOptions.MailType.None)
        {
            builder.Services.AddSingleton<IEmailService, NoneEmailService>(); // Add a dummy email service
            return builder;
        }

        // Add sender contact configuration
        builder.AddSenderContactConfiguration();
        await builder.AddEmailServiceTemplates();
        
        switch (mailOptions.Type)
        {
            case MailOptions.MailType.Mailjet:
                builder.AddMailjetEmailService();
                break;
            case MailOptions.MailType.Smtp:
                builder.AddSmtpEmailService();
                break;
            case MailOptions.MailType.AmazonSes:
                builder.AddAmazonSesEmailService();
                break;
            case MailOptions.MailType.None:
            default:
                throw new Exception("Unknown mail type");
        }

        return builder;
    }

    private static WebApplicationBuilder AddSenderContactConfiguration(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(builder.Configuration.GetRequiredSection(MailOptions.SenderSectionName).Get<MailSenderContact>() ?? throw new NullReferenceException());
        return builder;
    }

    private static async Task<WebApplicationBuilder> AddEmailServiceTemplates(this WebApplicationBuilder builder)
    {
        var accountActivation = EmailTemplate.ParseFromFileOrThrow("SmtpTemplates/AccountActivation.liquid");
        var passwordReset = EmailTemplate.ParseFromFileOrThrow("SmtpTemplates/PasswordReset.liquid");
        var emailVerification = EmailTemplate.ParseFromFileOrThrow("SmtpTemplates/EmailVerification.liquid");
        var emailChangeNotice = EmailTemplate.ParseFromFileOrThrow("SmtpTemplates/EmailChangeNotice.liquid");

        await Task.WhenAll(accountActivation, passwordReset, emailVerification, emailChangeNotice);

        builder.Services.AddSingleton(new EmailServiceTemplates
        {
            AccountActivation = await accountActivation,
            PasswordReset = await passwordReset,
            EmailVerification = await emailVerification,
            EmailChangeNotice = await emailChangeNotice,
        });
        return builder;
    }
}
