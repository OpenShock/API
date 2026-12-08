using MailKit.Security;
using OpenShock.Cron.Options;

namespace OpenShock.Cron.Tests.Options;

public sealed class SmtpSecurityTests
{
    private static SmtpOptions Options(ushort port, SmtpSecurity? security = null, bool? enableSsl = null)
        => new() { Host = "smtp.example.com", Port = port, Security = security, EnableSsl = enableSsl };

    [Test]
    [Arguments((ushort)465, SecureSocketOptions.SslOnConnect)]
    [Arguments((ushort)587, SecureSocketOptions.StartTls)]
    [Arguments((ushort)25, SecureSocketOptions.StartTls)]
    public async Task Default_IsAuto_PickedByPort(ushort port, SecureSocketOptions expected)
        => await Assert.That(Options(port).ToSecureSocketOptions()).IsEqualTo(expected);

    [Test]
    public async Task LegacyEnableSslTrue_On587_RequiresStartTls()
        => await Assert.That(Options(587, enableSsl: true).ToSecureSocketOptions()).IsEqualTo(SecureSocketOptions.StartTls);

    [Test]
    public async Task LegacyEnableSslFalse_KeepsOpportunisticStartTls()
        => await Assert.That(Options(587, enableSsl: false).ToSecureSocketOptions()).IsEqualTo(SecureSocketOptions.StartTlsWhenAvailable);

    [Test]
    public async Task ExplicitSecurity_WinsOverLegacyFlag()
        => await Assert.That(Options(587, SmtpSecurity.None, enableSsl: true).ToSecureSocketOptions()).IsEqualTo(SecureSocketOptions.None);
}
