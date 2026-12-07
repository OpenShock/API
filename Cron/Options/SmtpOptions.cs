using System.ComponentModel.DataAnnotations;
using MailKit.Security;
using Microsoft.Extensions.Options;
using OpenShock.Common.Options;

namespace OpenShock.Cron.Options;

public sealed class SmtpOptions
{
    public const string SectionName = MailOptions.SectionName + ":Smtp";

    [Required(AllowEmptyStrings = false)]
    public required string Host { get; init; }

    public ushort Port { get; init; } = 587;

    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    /// <summary>
    /// How the connection is secured. When unset, falls back to the legacy <see cref="EnableSsl"/> flag,
    /// and to <see cref="SmtpSecurity.Auto"/> when that is unset too.
    /// </summary>
    public SmtpSecurity? Security { get; init; }

    /// <summary>
    /// Legacy flag, superseded by <see cref="Security"/>. <c>true</c> maps to <see cref="SmtpSecurity.Auto"/>,
    /// <c>false</c> to <see cref="SmtpSecurity.StartTlsWhenAvailable"/>.
    /// </summary>
    public bool? EnableSsl { get; init; }

    public bool VerifyCertificate { get; init; } = true;
}

public enum SmtpSecurity
{
    /// <summary>Implicit TLS on port 465, required STARTTLS on any other port.</summary>
    Auto,
    SslOnConnect,
    StartTls,
    /// <summary>STARTTLS if the server offers it, otherwise plaintext. Vulnerable to downgrade.</summary>
    StartTlsWhenAvailable,
    None
}

public static class SmtpSecurityExtensions
{
    public static SecureSocketOptions ToSecureSocketOptions(this SmtpOptions options)
    {
        var security = options.Security ?? options.EnableSsl switch
        {
            false => SmtpSecurity.StartTlsWhenAvailable,
            _ => SmtpSecurity.Auto
        };

        return security switch
        {
            SmtpSecurity.Auto => options.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.StartTlsWhenAvailable => SecureSocketOptions.StartTlsWhenAvailable,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => throw new ArgumentOutOfRangeException(nameof(options), security, "Unknown SMTP security mode")
        };
    }
}

[OptionsValidator]
public sealed partial class SmtpOptionsValidator : IValidateOptions<SmtpOptions>
{
}
