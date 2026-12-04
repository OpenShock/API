using OpenShock.Common.Hubs;

namespace OpenShock.Common.Tests.Hubs;

public sealed class TrackedHubConnectionTests
{
    private static TrackedHubConnection Create() => new(null!, Guid.NewGuid(), sessionId: null, apiTokenId: Guid.NewGuid());

    [Test]
    public async Task NewConnection_IsNotValidated()
    {
        var connection = Create();

        await Assert.That(connection.WasValidatedWithin(TimeSpan.FromMinutes(1))).IsFalse();
    }

    [Test]
    public async Task MarkValidated_RecordsTheCheck()
    {
        var connection = Create();
        connection.MarkValidated();

        await Assert.That(connection.WasValidatedWithin(TimeSpan.FromMinutes(1))).IsTrue();
    }

    [Test]
    public async Task ResetValidation_ForcesTheNextCheck()
    {
        var connection = Create();
        connection.MarkValidated();
        connection.ResetValidation();

        await Assert.That(connection.WasValidatedWithin(TimeSpan.FromMinutes(1))).IsFalse();
    }
}
