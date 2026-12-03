using OpenShock.Common.Hubs;

namespace OpenShock.Common.Tests.Hubs;

public sealed class TrackedHubConnectionTests
{
    private static TrackedHubConnection Create() => new(null!, Guid.NewGuid(), sessionId: null, apiTokenId: Guid.NewGuid());

    [Test]
    public async Task TryMarkValidated_RecordsTheCheck()
    {
        var connection = Create();

        await Assert.That(connection.TryMarkValidated(connection.Generation)).IsTrue();
        await Assert.That(connection.WasValidatedWithin(TimeSpan.FromMinutes(1))).IsTrue();
    }

    [Test]
    public async Task TryMarkValidated_AfterAnInvalidation_DiscardsTheStaleCheck()
    {
        var connection = Create();
        connection.TryMarkValidated(connection.Generation);

        var generation = connection.Generation;
        connection.Invalidate();

        await Assert.That(connection.TryMarkValidated(generation)).IsFalse();
        await Assert.That(connection.WasValidatedWithin(TimeSpan.FromMinutes(1))).IsFalse();

        await Assert.That(connection.TryMarkValidated(connection.Generation)).IsTrue();
    }
}
