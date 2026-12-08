using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using OpenShock.Common.Options;

namespace OpenShock.Cron.Options;

public sealed class AmazonSesOptions
{
    public const string SectionName = MailOptions.SectionName + ":AmazonSes";

    [Required(AllowEmptyStrings = false)]
    public required string Region { get; init; }

    /// <summary>
    /// Leave empty together with <see cref="SecretAccessKey"/> to use the default AWS credential chain
    /// (AWS_* environment variables, shared profile, IAM role).
    /// </summary>
    public string AccessKeyId { get; init; } = string.Empty;

    public string SecretAccessKey { get; init; } = string.Empty;

    public string? ConfigurationSet { get; init; }
}

[OptionsValidator]
public sealed partial class AmazonSesOptionsValidator : IValidateOptions<AmazonSesOptions>
{
}
