using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.IntegrationTests.Shared;
using Testcontainers.PostgreSql;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Runs the PendingSignups migration over a database that still has never activated accounts in it, the way
/// production has: each becomes a pending signup, except the ones a person should look at first.
/// </summary>
public sealed class PendingSignupsMigrationTests
{
    private const string MigrationBefore = "20261203012615_PublicSharePasswords";

    [Test]
    public async Task NeverActivatedAccounts_BecomePendingSignups_AndTheRestIsLeftAlone()
    {
        await using var container = new PostgreSqlBuilder(image: ContainerImages.TimescaleDb)
            .WithCommand(ContainerImages.TimescaleDbCommand)
            .Build();
        await container.StartAsync();

        MigrationOpenShockContext CreateContext() => new(container.GetConnectionString(), false, NullLoggerFactory.Instance);

        var withPassword = Guid.CreateVersion7();
        var withOAuth = Guid.CreateVersion7();
        var activated = Guid.CreateVersion7();
        var staff = Guid.CreateVersion7();
        var deactivated = Guid.CreateVersion7();
        var ownsHub = Guid.CreateVersion7();
        var ownsApiToken = Guid.CreateVersion7();
        var twoIdentities = Guid.CreateVersion7();
        var noCredential = Guid.CreateVersion7();
        var invited = Guid.CreateVersion7();
        var passwordHash = HashingUtils.HashPassword("SeedPassword123#");

        await using (var db = CreateContext())
        {
            await db.GetService<IMigrator>().MigrateAsync(MigrationBefore);

            // Raw SQL, as the current model has user columns this schema version does not
            await InsertUser(db, withPassword, "migratepassword", passwordHash, isActivated: false);
            await InsertUser(db, withOAuth, "migrateoauth", passwordHash: null, isActivated: false);
            await InsertUser(db, activated, "migrateactivated", passwordHash, isActivated: true);
            await InsertUser(db, staff, "migratestaff", passwordHash, isActivated: false, RoleType.Staff);
            await InsertUser(db, deactivated, "migratedeactivated", passwordHash, isActivated: false);
            await InsertUser(db, ownsHub, "migratehub", passwordHash, isActivated: false);
            await InsertUser(db, ownsApiToken, "migrateapitoken", passwordHash, isActivated: false);
            await InsertUser(db, twoIdentities, "migratetwoidentities", passwordHash: null, isActivated: false);
            // Nothing to resume a signup with, so there is nothing to move it to.
            await InsertUser(db, noCredential, "migratenocredential", passwordHash: null, isActivated: false);
            await InsertUser(db, invited, "migrateinvited", passwordHash, isActivated: false);
            // Anyone can invite any account. The invite would be deleted with it and not come back.
            db.UserShareInvites.Add(new UserShareInvite { Id = Guid.CreateVersion7(), OwnerId = activated, RecipientUserId = invited });
            db.UserOAuthConnections.Add(new UserOAuthConnection { UserId = withOAuth, ProviderKey = "discord", ExternalId = "migrate-external-id", DisplayName = "External" });
            // A pending signup carries one identity, so moving this account would lose the other.
            db.UserOAuthConnections.AddRange(
                new UserOAuthConnection { UserId = twoIdentities, ProviderKey = "discord", ExternalId = "migrate-two-discord", DisplayName = "First" },
                new UserOAuthConnection { UserId = twoIdentities, ProviderKey = "google", ExternalId = "migrate-two-google", DisplayName = "Second" });
            db.UserDeactivations.Add(new UserDeactivation { DeactivatedUserId = deactivated, DeactivatedByUserId = deactivated, DeleteLater = false });
            db.Devices.Add(new Device { Id = Guid.CreateVersion7(), OwnerId = ownsHub, Name = "Hub", Token = "pending-signups-migration-token" });
            db.ApiTokens.Add(new ApiToken { Id = Guid.CreateVersion7(), UserId = ownsApiToken, Name = "Token", TokenHash = HashingUtils.HashToken("pending-signups-migration-api-token"), CreatedByIp = IPAddress.Loopback, Permissions = [PermissionType.Shockers_Use] });
            await db.SaveChangesAsync();

            // The table the migration drops, with the link that was mailed for one of the accounts.
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO user_activation_requests (user_id, token_hash, email_send_attempts) VALUES ({withPassword}, {HashingUtils.HashToken("mailed-link-token")}, 1)");
        }

        await using (var db = CreateContext())
        {
            await db.Database.MigrateAsync();
        }

        await using (var db = CreateContext())
        {
            var users = await db.Users.AsNoTracking().Select(u => u.Id).ToListAsync();
            await Assert.That(users).DoesNotContain(withPassword);
            await Assert.That(users).DoesNotContain(withOAuth);
            await Assert.That(users).Contains(activated);
            await Assert.That(users).Contains(staff);
            await Assert.That(users).Contains(deactivated);
            await Assert.That(users).Contains(ownsHub);
            await Assert.That(users).Contains(ownsApiToken);
            await Assert.That(users).Contains(twoIdentities);
            await Assert.That(users).Contains(noCredential);
            await Assert.That(users).Contains(invited);
            await Assert.That(await db.UserShareInvites.AsNoTracking().AnyAsync(i => i.RecipientUserId == invited)).IsTrue();
            await Assert.That(await db.UserOAuthConnections.AsNoTracking().CountAsync(c => c.UserId == twoIdentities)).IsEqualTo(2);

            var pending = await db.PendingSignups.AsNoTracking().ToDictionaryAsync(p => p.Id);
            await Assert.That(pending.Count).IsEqualTo(2);

            // Same id, address, username and credential, so signing in with it finds the signup again.
            var password = pending[withPassword];
            await Assert.That(password.Email).IsEqualTo("migratepassword@test.org");
            await Assert.That(password.Username).IsEqualTo("migratepassword");
            await Assert.That(password.PasswordHash).IsEqualTo(passwordHash);
            await Assert.That(password.OAuthProviderKey).IsNull();
            // No code is accepted until one has been mailed, and the link mailed before is worth nothing.
            await Assert.That(password.CodeSentAt).IsNull();
            await Assert.That(password.CodeHash).IsNotEqualTo(HashingUtils.HashToken("mailed-link-token"));
            await Assert.That(password.CodeHash.Length).IsEqualTo(64);
            // The lifetime starts over at the migration.
            await Assert.That(password.CreatedAt).IsGreaterThan(DateTime.UtcNow - TimeSpan.FromMinutes(5));

            var oauth = pending[withOAuth];
            await Assert.That(oauth.PasswordHash).IsNull();
            await Assert.That(oauth.OAuthProviderKey).IsEqualTo("discord");
            await Assert.That(oauth.OAuthExternalId).IsEqualTo("migrate-external-id");
            await Assert.That(oauth.OAuthDisplayName).IsEqualTo("External");

            // The identity is free again for the account the signup turns into.
            await Assert.That(await db.UserOAuthConnections.AsNoTracking().AnyAsync(c => c.ExternalId == "migrate-external-id")).IsFalse();
        }
    }

    private static async Task InsertUser(OpenShockContext db, Guid id, string name, string? passwordHash, bool isActivated, params RoleType[] roles)
    {
        var email = $"{name}@test.org";
        var createdAt = DateTime.UtcNow - TimeSpan.FromDays(30);
        DateTime? activatedAt = isActivated ? createdAt : null;

        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, name, email, password_hash, roles, created_at, activated_at) VALUES ({id}, {name}, {email}, {passwordHash}, {roles}, {createdAt}, {activatedAt})");
    }
}
