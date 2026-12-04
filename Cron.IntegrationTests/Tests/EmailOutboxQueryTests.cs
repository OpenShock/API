using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.Cron.IntegrationTests.Tests;

/// <summary>
/// Which rows the delivery job's claim query (<see cref="EmailOutboxQueries.DueForDelivery"/>) picks up, run as
/// the job runs it: through the Cron host's pooled context, inside a transaction.
/// </summary>
// A delivery run in another class would claim or lock these rows first
[NotInParallel("email-outbox")]
public sealed class EmailOutboxQueryTests
{
    [ClassDataSource<CronApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required CronApplicationFactory Factory { get; init; }

    [Test]
    public async Task DueForDelivery_ClaimsDuePendingAndLapsedSending_OldestFirst_NotFutureOrTerminal()
    {
        var recipient = UniqueNames.Email("outbox-claim");
        var now = DateTime.UtcNow;

        var duePending = await SeedAsync(recipient, EmailStatus.Pending, now - TimeSpan.FromMinutes(10));
        var lapsedSending = await SeedAsync(recipient, EmailStatus.Sending, now - TimeSpan.FromMinutes(5));
        await SeedAsync(recipient, EmailStatus.Pending, now + TimeSpan.FromHours(1)); // scheduled retry, not yet due
        await SeedAsync(recipient, EmailStatus.Sending, now + TimeSpan.FromHours(1)); // lease still held
        await SeedAsync(recipient, EmailStatus.Sent, now - TimeSpan.FromMinutes(5));
        await SeedAsync(recipient, EmailStatus.Failed, now - TimeSpan.FromMinutes(5));
        await SeedAsync(recipient, EmailStatus.Skipped, now - TimeSpan.FromMinutes(5));

        try
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();

            var claimed = await db.EmailOutbox.DueForDelivery(1000).ToListAsync();

            var ours = claimed.Where(m => m.Recipient == recipient).Select(m => m.Id).ToArray();
            await Assert.That(ours.Length).IsEqualTo(2);
            await Assert.That(ours[0]).IsEqualTo(duePending);
            await Assert.That(ours[1]).IsEqualTo(lapsedSending);
        }
        finally
        {
            await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
            await db.EmailOutbox.Where(m => m.Recipient == recipient).ExecuteDeleteAsync();
        }
    }

    private async Task<Guid> SeedAsync(string recipient, EmailStatus status, DateTime nextAttemptAt)
    {
        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        var message = EmailOutboxMessage.Create(
            EmailType.PasswordReset, recipient, "Claim",
            new Dictionary<string, string> { ["k"] = "v" });
        message.Status = status;
        message.NextAttemptAt = nextAttemptAt;
        db.EmailOutbox.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    }
}
