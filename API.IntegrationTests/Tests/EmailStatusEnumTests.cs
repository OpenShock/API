using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NpgsqlTypes;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Every <see cref="EmailStatus"/> the code can write exists in the database's <c>email_status</c> type. The delivery
/// flows only ever reach some of the states, so a value added without a migration would only fail in production.
/// </summary>
public sealed class EmailStatusEnumTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task EveryEmailStatus_IsAValueOfTheDatabaseEnum()
    {
        var mapped = Enum.GetNames<EmailStatus>()
            .Select(name => typeof(EmailStatus).GetField(name)!.GetCustomAttribute<PgNameAttribute>()!.PgName)
            .ToHashSet();

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var inDatabase = await db.Database
            .SqlQueryRaw<string>("""SELECT unnest(enum_range(NULL::email_status))::text AS "Value" """)
            .ToListAsync();

        await Assert.That(inDatabase).IsEquivalentTo(mapped);
    }
}
