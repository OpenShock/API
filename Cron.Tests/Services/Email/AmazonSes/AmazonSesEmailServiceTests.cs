using Amazon.SimpleEmailV2.Model;
using OpenShock.Cron.Services.Email;
using OpenShock.Cron.Services.Email.AmazonSes;

namespace OpenShock.Cron.Tests.Services.Email.AmazonSes;

public sealed class AmazonSesEmailServiceTests
{
    [Test]
    public async Task Classify_MessageRejected_IsPermanent()
        => await Assert.That(AmazonSesEmailService.Classify(new MessageRejectedException("rejected"))).IsEqualTo(EmailSendResult.PermanentFailure);

    [Test]
    public async Task Classify_BadRequest_IsPermanent()
        => await Assert.That(AmazonSesEmailService.Classify(new BadRequestException("bad"))).IsEqualTo(EmailSendResult.PermanentFailure);

    [Test]
    public async Task Classify_Throttled_IsTransient()
        => await Assert.That(AmazonSesEmailService.Classify(new TooManyRequestsException("slow down"))).IsEqualTo(EmailSendResult.TransientFailure);

    [Test]
    public async Task Classify_SendingPaused_IsTransient()
        => await Assert.That(AmazonSesEmailService.Classify(new SendingPausedException("paused"))).IsEqualTo(EmailSendResult.TransientFailure);

    [Test]
    public async Task Classify_NetworkFailure_IsTransient()
        => await Assert.That(AmazonSesEmailService.Classify(new HttpRequestException("down"))).IsEqualTo(EmailSendResult.TransientFailure);
}
