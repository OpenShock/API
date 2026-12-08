using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Microsoft.Extensions.Options;
using OpenShock.Cron.Options;

namespace OpenShock.Cron.Services.Email.AmazonSes;

public static class AmazonSesEmailServiceExtension
{
    public static WebApplicationBuilder AddAmazonSesEmailService(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetRequiredSection(AmazonSesOptions.SectionName);

        builder.Services.Configure<AmazonSesOptions>(section);
        builder.Services.AddSingleton<IValidateOptions<AmazonSesOptions>, AmazonSesOptionsValidator>();
        builder.Services.AddSingleton<AmazonSesOptions>(sp => sp.GetRequiredService<IOptions<AmazonSesOptions>>().Value);

        builder.Services.AddSingleton<IAmazonSimpleEmailServiceV2>(sp =>
        {
            var options = sp.GetRequiredService<AmazonSesOptions>();
            var region = RegionEndpoint.GetBySystemName(options.Region);

            var hasKeyId = !string.IsNullOrEmpty(options.AccessKeyId);
            var hasSecret = !string.IsNullOrEmpty(options.SecretAccessKey);
            if (hasKeyId != hasSecret)
                throw new InvalidOperationException("Amazon SES AccessKeyId and SecretAccessKey must be set together");

            return hasKeyId
                ? new AmazonSimpleEmailServiceV2Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey), region)
                : new AmazonSimpleEmailServiceV2Client(region);
        });

        builder.Services.AddSingleton<IEmailService, AmazonSesEmailService>();

        return builder;
    }
}
