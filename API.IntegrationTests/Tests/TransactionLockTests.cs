using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// <see cref="TransactionLockExtensions.TryLockForTransactionAsync"/> against real Postgres.
/// </summary>
public sealed class TransactionLockTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // The database treats a name in another case, or with an accented letter written another way, as the
    // same username. They have to be the same lock too, or two requests could each take "the" name at the
    // same moment.
    [Test]
    [Arguments("café", "café")]
    [Arguments("café", "CAFÉ")]
    public async Task NameTheDatabaseTreatsAsTheSame_IsTheSameLock(string held, string asked)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var holderScope = WebApplicationFactory.Services.CreateAsyncScope();
        var holder = holderScope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        await Assert.That(await holder.Database.TryLockForTransactionAsync("lock-test:" + held + suffix)).IsTrue();

        await using var otherScope = WebApplicationFactory.Services.CreateAsyncScope();
        var other = otherScope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await using var otherTransaction = await other.Database.BeginTransactionAsync();

        await Assert.That(await other.Database.TryLockForTransactionAsync("lock-test:" + asked + suffix)).IsFalse();
        await Assert.That(await other.Database.TryLockForTransactionAsync("lock-test:other" + suffix)).IsTrue();
    }
}
