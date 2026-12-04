using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenShock.Common.Models;

namespace OpenShock.Common.Tests.Models;

/// <summary>
/// <see cref="AuditMetadata"/> is closed, so the compiler keeps every subtype in this assembly, but it can't check that
/// each one is also registered for polymorphic JSON. An unregistered subtype only fails once it gets serialized.
/// </summary>
public sealed class AuditMetadataTests
{
    private static readonly Type[] Subtypes = typeof(AuditMetadata).Assembly.GetTypes()
        .Where(t => t != typeof(AuditMetadata) && typeof(AuditMetadata).IsAssignableFrom(t))
        .ToArray();

    private static readonly JsonDerivedTypeAttribute[] Registrations =
        typeof(AuditMetadata).GetCustomAttributes<JsonDerivedTypeAttribute>().ToArray();

    [Test]
    public async Task EverySubtype_IsRegisteredForJson()
    {
        var registered = Registrations.Select(r => r.DerivedType).ToHashSet();
        var unregistered = Subtypes.Where(t => !registered.Contains(t)).Select(t => t.Name).ToArray();

        await Assert.That(Subtypes).IsNotEmpty();
        await Assert.That(unregistered).IsEmpty();
    }

    // The discriminator is stored in the audit log's jsonb column, so renaming one orphans every existing row.
    [Test]
    public async Task Discriminators_AreUnchanged()
    {
        var expected = new Dictionary<Type, string>
        {
            [typeof(LoginMetadata)] = "login",
            [typeof(UsernameChangedMetadata)] = "usernameChanged",
            [typeof(EmailChangeRequestedMetadata)] = "emailChangeRequested",
            [typeof(EmailChangedMetadata)] = "emailChanged",
            [typeof(ApiTokenCreatedMetadata)] = "apiTokenCreated",
            [typeof(ApiTokenDeletedMetadata)] = "apiTokenDeleted",
            [typeof(OAuthConnectedMetadata)] = "oauthConnected",
            [typeof(OAuthDisconnectedMetadata)] = "oauthDisconnected",
            [typeof(AccountDeactivatedMetadata)] = "accountDeactivated",
            [typeof(AutomationTokenCreatedMetadata)] = "automationTokenCreated",
            [typeof(AutomationTokenUpdatedMetadata)] = "automationTokenUpdated",
            [typeof(AutomationTokenRotatedMetadata)] = "automationTokenRotated",
            [typeof(AutomationTokenDeletedMetadata)] = "automationTokenDeleted",
            [typeof(AutomationTokenUsedMetadata)] = "automationTokenUsed",
        };

        var actual = Registrations.Select(r => $"{r.DerivedType.Name}={r.TypeDiscriminator}").Order().ToArray();

        await Assert.That(actual).IsEquivalentTo(expected.Select(kv => $"{kv.Key.Name}={kv.Value}").Order().ToArray());
    }

    [Test]
    public async Task Metadata_RoundTripsThroughTheBaseType()
    {
        // Same call shape as the EF value converter in OpenShockContext
        AuditMetadata metadata = new UsernameChangedMetadata("old", "new");

        var json = JsonSerializer.Serialize(metadata, (JsonSerializerOptions?)null);
        var back = JsonSerializer.Deserialize<AuditMetadata>(json, (JsonSerializerOptions?)null);

        await Assert.That(json).Contains("\"t\":\"usernameChanged\"");
        await Assert.That(back).IsEqualTo(metadata);
    }
}
