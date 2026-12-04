using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Covers behaviour that lives in the database rather than in C#: the case-insensitive email collation, the
/// username blacklist query, the audit log metadata column, the check constraints and the control stats refresh
/// policy.
/// </summary>
public sealed class DatabaseConstraintTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Email_LookupAndUniquenessIgnoreCase()
    {
        var email = UniqueNames.Email("dbemail");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("dbemail"), email, "SecurePassword123#");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        // The column's collation makes the lookup ignore case, the unique index's own collation the uniqueness
        var found = await db.Users.Where(u => u.Email == email.ToUpperInvariant()).Select(u => u.Id).ToListAsync();
        await Assert.That(found).IsEquivalentTo([userId]);

        db.Users.Add(new User
        {
            Name = UniqueNames.Username("dbemail"),
            Email = email.ToUpperInvariant(),
            PasswordHash = null,
            ActivatedAt = DateTime.UtcNow
        });

        var exception = await Assert.That(() => db.SaveChangesAsync()).Throws<DbUpdateException>();
        await Assert.That((exception!.InnerException as PostgresException)?.SqlState).IsEqualTo(PostgresErrorCodes.UniqueViolation);
    }

    [Test]
    public async Task UserNameBlacklist_MatchesExactAndContainedEntries()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var exact = new UserNameBlacklist { Value = "ZqxExactEntry", MatchType = MatchTypeEnum.Exact };
        var contains = new UserNameBlacklist { Value = "Zqx_Part", MatchType = MatchTypeEnum.Contains };
        var percent = new UserNameBlacklist { Value = "Zqx%Pct", MatchType = MatchTypeEnum.Contains };
        // Ends in a sigma, which lower() would turn into a final ς that no longer matches the mid-word σ below
        var sigma = new UserNameBlacklist { Value = "ΖΚΞΟΣ", MatchType = MatchTypeEnum.Contains };
        // Precomposed é, matched below against e followed by a combining acute accent
        var accent = new UserNameBlacklist { Value = "ZqxCaf\u00E9", MatchType = MatchTypeEnum.Contains };
        db.UserNameBlacklists.AddRange(exact, contains, percent, sigma, accent);
        await db.SaveChangesAsync();

        try
        {
            async Task<Guid[]> Matching(string username) =>
                await db.UserNameBlacklists.Matching(username).Select(x => x.Id).ToArrayAsync();

            await Assert.That(await Matching("zqxexactentry")).IsEquivalentTo([exact.Id]);
            // An exact entry is not a substring match
            await Assert.That(await Matching("xzqxexactentryx")).IsEmpty();
            await Assert.That(await Matching("some_ZQX_PART_name")).IsEquivalentTo([contains.Id]);
            // The underscore in the entry is literal, not a single character wildcard
            await Assert.That(await Matching("somezqxxpartname")).IsEmpty();
            // The percent sign is literal too, not a wildcard
            await Assert.That(await Matching("a_zqx%pct_b")).IsEquivalentTo([percent.Id]);
            await Assert.That(await Matching("zqxanythingpct")).IsEmpty();
            // Case folding is context independent, so the entry still matches as a prefix of a longer name
            await Assert.That(await Matching("ΖΚΞΟΣΑ")).IsEquivalentTo([sigma.Id]);
            await Assert.That(await Matching("ζκξοσα")).IsEquivalentTo([sigma.Id]);
            // Canonically equivalent accents match whichever way they are written
            await Assert.That(await Matching("xxZQXCAFE\u0301yy")).IsEquivalentTo([accent.Id]);
        }
        finally
        {
            Guid[] ids = [exact.Id, contains.Id, percent.Id, sigma.Id, accent.Id];
            await db.UserNameBlacklists.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }

    [Test]
    public async Task AuditLog_MetadataKeepsItsSubtype()
    {
        // Left to Npgsql's own JSON mapping, the runtime type is serialized without its discriminator and reads
        // back as the base type
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("dbaudit"), UniqueNames.Email("dbaudit"), "SecurePassword123#");
        var sessionId = Guid.CreateVersion7();

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var entry = new UserAuditLog
        {
            UserId = userId,
            ActorId = userId,
            Action = AuditAction.Login,
            IpAddress = IPAddress.Loopback,
            Metadata = new LoginMetadata(sessionId),
            CreatedAt = DateTime.UtcNow
        };
        db.UserAuditLogs.Add(entry);
        await db.SaveChangesAsync();

        var stored = await db.UserAuditLogs.AsNoTracking().FirstAsync(x => x.Id == entry.Id);

        await Assert.That(stored.Metadata).IsEqualTo(new LoginMetadata(sessionId));
    }

    [Test]
    public async Task ApiToken_RejectsControlLimitsOutOfRange()
    {
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("dbtokenlimits"), UniqueNames.Email("dbtokenlimits"), "SecurePassword123#");
        var (tokenId, _) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, userId);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var aboveMaximum = await Assert.That(() => db.ApiTokens
                .Where(t => t.Id == tokenId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.ShockerControlIntensityMax, (byte)101)))
            .Throws<PostgresException>();
        await Assert.That(aboveMaximum!.SqlState).IsEqualTo(PostgresErrorCodes.CheckViolation);

        var minimumAboveMaximum = await Assert.That(() => db.ApiTokens
                .Where(t => t.Id == tokenId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ShockerControlIntensityMin, (byte)60)
                    .SetProperty(t => t.ShockerControlIntensityMax, (byte)40)))
            .Throws<PostgresException>();
        await Assert.That(minimumAboveMaximum!.SqlState).IsEqualTo(PostgresErrorCodes.CheckViolation);
    }

    [Test]
    public async Task ControlStats_HasRefreshPolicy()
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var policies = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM timescaledb_information.jobs
            WHERE proc_name = 'policy_refresh_continuous_aggregate' AND hypertable_name = 'control_stats'
            """).SingleAsync();

        await Assert.That(policies).IsEqualTo(1);
    }
}
