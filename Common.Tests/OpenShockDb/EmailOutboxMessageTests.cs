using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Tests.OpenShockDb;

/// <summary>
/// Each factory owns the (type, payload key, coalesce key) triple of its email. The coalesce key decides which
/// rows supersede each other, so newest-wins types must key on the user (or signup), not on the request row.
/// </summary>
public sealed class EmailOutboxMessageTests
{
    private static readonly Guid RequestId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Test]
    public async Task ForAccountActivation_KeysOnTheSignup()
    {
        var message = EmailOutboxMessage.ForAccountActivation(RequestId, "user@example.com", "User");

        await Assert.That(message.Type).IsEqualTo(EmailType.AccountActivation);
        await Assert.That(message.Status).IsEqualTo(EmailStatus.Pending);
        await Assert.That(message.Recipient).IsEqualTo("user@example.com");
        await Assert.That(message.RecipientName).IsEqualTo("User");
        await Assert.That(message.Payload[EmailOutboxPayloadKeys.PendingSignupId]).IsEqualTo(RequestId.ToString());
        await Assert.That(message.CoalesceKey).IsEqualTo($"activation:{RequestId}");
    }

    [Test]
    public async Task ForPasswordReset_KeysOnTheUser()
    {
        var message = EmailOutboxMessage.ForPasswordReset(RequestId, UserId, "user@example.com", null);

        await Assert.That(message.Type).IsEqualTo(EmailType.PasswordReset);
        await Assert.That(message.Payload[EmailOutboxPayloadKeys.PasswordResetId]).IsEqualTo(RequestId.ToString());
        await Assert.That(message.CoalesceKey).IsEqualTo($"pwreset:{UserId}");
    }

    [Test]
    public async Task ForEmailVerification_KeysOnTheUser()
    {
        var message = EmailOutboxMessage.ForEmailVerification(RequestId, UserId, "new@example.com", null);

        await Assert.That(message.Type).IsEqualTo(EmailType.EmailVerification);
        await Assert.That(message.Payload[EmailOutboxPayloadKeys.EmailChangeId]).IsEqualTo(RequestId.ToString());
        await Assert.That(message.CoalesceKey).IsEqualTo($"emailchange:{UserId}");
    }

    [Test]
    public async Task ForEmailChangeNotice_IsNeverCoalesced()
    {
        var message = EmailOutboxMessage.ForEmailChangeNotice("new@example.com", "old@example.com", null);

        await Assert.That(message.Type).IsEqualTo(EmailType.EmailChangeNotice);
        await Assert.That(message.Recipient).IsEqualTo("old@example.com");
        await Assert.That(message.Payload[EmailOutboxPayloadKeys.NewEmail]).IsEqualTo("new@example.com");
        await Assert.That(message.CoalesceKey).IsNull();
    }

    [Test]
    public async Task ForPreview_FlagsPreviewAndNeverCoalesces()
    {
        var message = EmailOutboxMessage.ForPreview(EmailType.PasswordReset, "admin@example.com", "Admin");

        await Assert.That(message.Status).IsEqualTo(EmailStatus.Pending);
        await Assert.That(message.Type).IsEqualTo(EmailType.PasswordReset);
        await Assert.That(message.Recipient).IsEqualTo("admin@example.com");
        // Never coalesced, so every test send is delivered on its own.
        await Assert.That(message.CoalesceKey).IsNull();
        await Assert.That(message.Payload[EmailOutboxPayloadKeys.Preview]).IsEqualTo("true");
    }
}
