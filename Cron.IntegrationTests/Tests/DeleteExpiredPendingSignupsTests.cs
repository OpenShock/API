using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.Cron.Jobs;

namespace OpenShock.Cron.IntegrationTests.Tests;

/// <summary>
/// Runs the pending-signup cleanup against real Postgres.
/// </summary>
// Shares its database with EmailOutboxDeliveryTests, which seeds an expired signup and reads it back: this
// job would delete that row in between, so the two classes take turns.
[NotInParallel("email-outbox")]
public sealed class DeleteExpiredPendingSignupsTests
{
    [ClassDataSource<CronApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required CronApplicationFactory Factory { get; init; }

    [Test]
    public async Task Execute_DeletesOnlyPendingSignupsPastTheirLifetime()
    {
        var expired = Guid.CreateVersion7();
        var live = Guid.CreateVersion7();

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            db.PendingSignups.Add(NewPendingSignup(expired, DateTime.UtcNow - Duration.PendingSignupLifetime - TimeSpan.FromHours(1)));
            db.PendingSignups.Add(NewPendingSignup(live, DateTime.UtcNow - TimeSpan.FromHours(1)));
            await db.SaveChangesAsync();
        }

        await using var scope = Factory.Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<DeleteExpiredPendingSignupsJob>(scope.ServiceProvider);

        await job.Execute();

        await using var verify = await Factory.DbContextFactory.CreateDbContextAsync();
        var remaining = await verify.PendingSignups
            .Where(p => p.Id == expired || p.Id == live)
            .Select(p => p.Id)
            .ToListAsync();

        await Assert.That(remaining).DoesNotContain(expired);
        await Assert.That(remaining).Contains(live);
    }

    private static PendingSignup NewPendingSignup(Guid id, DateTime createdAt)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        return new PendingSignup
        {
            Id = id,
            Email = $"pending-{suffix}@test.org",
            Username = $"pending{suffix}",
            PasswordHash = HashingUtils.HashPassword("SeedPassword123#"),
            CodeHash = HashingUtils.HashToken(Guid.NewGuid().ToString("N")),
            CreatedAt = createdAt
        };
    }
}
