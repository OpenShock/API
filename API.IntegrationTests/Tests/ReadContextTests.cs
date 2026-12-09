using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The read context, which without a ReadConn points at the same database, must read but never write: not through
/// EF's change tracker and not through SQL, which the server refuses since its transactions are read-only.
/// </summary>
public sealed class ReadContextTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Reads_SeeWrittenRows()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("readctx"), UniqueNames.Email("readctx"), "SecurePassword123#");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var readDb = scope.ServiceProvider.GetRequiredService<OpenShockReadContext>();

        var user = await readDb.Users.SingleAsync(x => x.Id == userId);
        await Assert.That(readDb.ChangeTracker.Entries().Count()).IsEqualTo(0);
        await Assert.That(user.Id).IsEqualTo(userId);
    }

    [Test]
    public async Task SaveChanges_Throws()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var readDb = scope.ServiceProvider.GetRequiredService<OpenShockReadContext>();

        readDb.UserNameBlacklists.Add(new UserNameBlacklist { Value = "ReadCtxNeverWritten", MatchType = MatchTypeEnum.Exact });

        await Assert.That(() => readDb.SaveChangesAsync()).Throws<InvalidOperationException>();
        await Assert.That(() => readDb.SaveChanges()).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task RawWrite_IsRefusedByTheServer()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var readDb = scope.ServiceProvider.GetRequiredService<OpenShockReadContext>();

        var exception = await Assert.That(() => readDb.Database.ExecuteSqlAsync(
                $"INSERT INTO user_name_blacklist (id, value, match_type) VALUES (gen_random_uuid(), 'ReadCtxRaw', 'exact')"))
            .Throws<PostgresException>();
        await Assert.That(exception!.SqlState).IsEqualTo(PostgresErrorCodes.ReadOnlySqlTransaction);
    }

    [Test]
    public async Task BulkUpdate_IsRefusedByTheServer()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var readDb = scope.ServiceProvider.GetRequiredService<OpenShockReadContext>();

        // ExecuteUpdate bypasses SaveChanges, so only the server stops it
        var exception = await Assert.That(() => readDb.Users
                .Where(x => x.Id == Guid.Empty)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, "never")))
            .Throws<PostgresException>();
        await Assert.That(exception!.SqlState).IsEqualTo(PostgresErrorCodes.ReadOnlySqlTransaction);
    }

    [Test]
    public async Task WriteContext_StillWrites()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var updated = await db.Users.Where(x => x.Id == Guid.Empty).ExecuteUpdateAsync(s => s.SetProperty(x => x.Name, "never"));
        await Assert.That(updated).IsEqualTo(0);
    }
}
