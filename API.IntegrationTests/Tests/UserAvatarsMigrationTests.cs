using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;
using Testcontainers.PostgreSql;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Takes the UserAvatars migration back and applies it again. It adds labels to an enum, which PostgreSQL
/// cannot remove again, so its way back is written by hand: after it the schema has to be the one the
/// migration before describes, and the migration has to apply to that again.
/// </summary>
public sealed class UserAvatarsMigrationTests
{
    private const string MigrationBefore = "20261209195958_UserRateLimitFlags";

    private static readonly string[] LabelsBefore =
    [
        "login", "logout", "password_changed", "email_change_requested", "email_changed", "username_changed",
        "api_token_created", "api_token_deleted", "oauth_connected", "oauth_disconnected", "account_deactivated",
        "account_reactivated", "account_deleted", "automation_token_created", "automation_token_updated",
        "automation_token_rotated", "automation_token_deleted", "automation_token_used"
    ];

    private static readonly string[] LabelsAfter = [.. LabelsBefore, "avatar_changed", "avatar_removed"];

    [Test]
    public async Task Downgrade_RestoresTheSchemaBefore_AndTheMigrationAppliesAgain()
    {
        await using var container = new PostgreSqlBuilder(image: ContainerImages.TimescaleDb)
            .WithCommand(ContainerImages.TimescaleDbCommand)
            .Build();
        await container.StartAsync();

        MigrationOpenShockContext CreateContext() => new(container.GetConnectionString(), false, NullLoggerFactory.Instance);

        var userId = Guid.CreateVersion7();

        await using (var db = CreateContext())
        {
            await db.Database.MigrateAsync();
            await Assert.That(await AuditActionLabels(db)).IsEquivalentTo(LabelsAfter);

            db.Users.Add(new User { Id = userId, Name = "migrateavatar", Email = "migrateavatar@test.org", PasswordHash = null, ActivatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();

            // Raw SQL, so that nothing here depends on how the enum is mapped while its type is replaced
            await InsertAuditEntry(db, userId, "login");
            await InsertAuditEntry(db, userId, "avatar_changed");
            await InsertAuditEntry(db, userId, "avatar_removed");
        }

        await using (var db = CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(MigrationBefore);

            await Assert.That(await ColumnExists(db, "avatar_id")).IsFalse();
            await Assert.That(await ColumnExists(db, "use_gravatar")).IsFalse();
            await Assert.That(await AuditActionLabels(db)).IsEquivalentTo(LabelsBefore);
            await Assert.That(await EnumTypes(db, "audit_action%")).IsEquivalentTo(["audit_action"]);
            await Assert.That(await AuditActionColumnType(db)).IsEqualTo("audit_action");
            // Entries of actions the schema still knows are kept
            await Assert.That(await AuditEntries(db, userId)).IsEquivalentTo(["login"]);
        }

        await using (var db = CreateContext())
        {
            await db.Database.MigrateAsync();

            await Assert.That(await ColumnExists(db, "avatar_id")).IsTrue();
            await Assert.That(await ColumnExists(db, "use_gravatar")).IsTrue();
            await Assert.That(await AuditActionLabels(db)).IsEquivalentTo(LabelsAfter);
            await Assert.That(await AuditEntries(db, userId)).IsEquivalentTo(["login"]);

            await InsertAuditEntry(db, userId, "avatar_changed");
            await Assert.That(await AuditEntries(db, userId)).IsEquivalentTo(["login", "avatar_changed"]);
        }
    }

    private static Task InsertAuditEntry(OpenShockContext db, Guid userId, string action) => db.Database.ExecuteSqlAsync(
        $"INSERT INTO user_audit_logs (id, user_id, actor_id, action, created_at) VALUES ({Guid.CreateVersion7()}, {userId}, {userId}, {action}::audit_action, {DateTime.UtcNow})");

    private static Task<List<string>> AuditEntries(OpenShockContext db, Guid userId) => db.Database
        .SqlQuery<string>($"SELECT action::text AS \"Value\" FROM user_audit_logs WHERE user_id = {userId}")
        .ToListAsync();

    private static async Task<bool> ColumnExists(OpenShockContext db, string column)
    {
        var count = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'users' AND column_name = {column}")
            .SingleAsync();
        return count == 1;
    }

    private static Task<string> AuditActionColumnType(OpenShockContext db) => db.Database
        .SqlQuery<string>($"SELECT udt_name::text AS \"Value\" FROM information_schema.columns WHERE table_name = 'user_audit_logs' AND column_name = 'action'")
        .SingleAsync();

    private static Task<List<string>> EnumTypes(OpenShockContext db, string like) => db.Database
        .SqlQuery<string>($"SELECT typname::text AS \"Value\" FROM pg_type WHERE typtype = 'e' AND typname LIKE {like}")
        .ToListAsync();

    private static Task<List<string>> AuditActionLabels(OpenShockContext db) => db.Database
        .SqlQuery<string>($"SELECT e.enumlabel::text AS \"Value\" FROM pg_enum e JOIN pg_type t ON t.oid = e.enumtypid WHERE t.typname = 'audit_action'")
        .ToListAsync();
}
