using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Cron.IntegrationTests.Helpers;
using OpenShock.Cron.Jobs;

namespace OpenShock.Cron.IntegrationTests.Tests;

/// <summary>
/// Runs the jobs that delete avatars against real Postgres and a bucket filled by hand.
/// </summary>
public sealed class AvatarCleanupTests
{
    private static readonly TimeSpan Old = Duration.AvatarOrphanGracePeriod + TimeSpan.FromHours(1);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    [ClassDataSource<CronApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required CronApplicationFactory Factory { get; init; }

    [Test]
    public async Task DeleteOrphanedAvatars_DeletesWhatNoUserPointsAt_AndNothingElse()
    {
        var storage = new FakeAvatarStorage();

        var withAvatar = await CreateUser(avatarId: Guid.CreateVersion7());
        var replacedAvatar = await CreateUser(avatarId: Guid.CreateVersion7());
        var removedAvatar = await CreateUser(avatarId: null);
        var justUploaded = await CreateUser(avatarId: null);
        var deletedUser = Guid.CreateVersion7();

        var current = storage.Add(withAvatar.Id, withAvatar.AvatarId!.Value, Old);
        var currentOfReplaced = storage.Add(replacedAvatar.Id, replacedAvatar.AvatarId!.Value, Old);
        var previousOfReplaced = storage.Add(replacedAvatar.Id, Guid.CreateVersion7(), Old);
        var ofRemoved = storage.Add(removedAvatar.Id, Guid.CreateVersion7(), Old);
        var ofDeletedUser = storage.Add(deletedUser, Guid.CreateVersion7(), Old);
        // Written, but the user does not point at it yet: an upload that is still on its way
        var onItsWay = storage.Add(justUploaded.Id, Guid.CreateVersion7(), Fresh);
        storage.AddOther("not-an-avatar.txt", Old);
        storage.AddOther($"{deletedUser:N}/readme", Old);

        var deleted = await RunOrphanJob(storage);

        await Assert.That(deleted).IsEqualTo(3);
        await Assert.That(storage.Keys).Contains(current);
        await Assert.That(storage.Keys).Contains(currentOfReplaced);
        await Assert.That(storage.Keys).Contains(onItsWay);
        await Assert.That(storage.Keys).Contains("not-an-avatar.txt");
        await Assert.That(storage.Keys).Contains($"{deletedUser:N}/readme");
        await Assert.That(storage.Keys).DoesNotContain(previousOfReplaced);
        await Assert.That(storage.Keys).DoesNotContain(ofRemoved);
        await Assert.That(storage.Keys).DoesNotContain(ofDeletedUser);
    }

    [Test]
    public async Task DeleteOrphanedAvatars_WhenMostOfTheBucketLooksOrphaned_DeletesNothing()
    {
        // What the job sees when it is pointed at a bucket that belongs to another database
        var storage = new FakeAvatarStorage();
        for (var i = 0; i < 30; i++) storage.Add(Guid.CreateVersion7(), Guid.CreateVersion7(), Old);

        var deleted = await RunOrphanJob(storage);

        await Assert.That(deleted).IsEqualTo(0);
        await Assert.That(storage.Keys.Count).IsEqualTo(30);
    }

    [Test]
    public async Task DeleteOrphanedAvatars_WhenMostOfTheBucketIsOrphaned_AndThatIsAllowed_DeletesThem()
    {
        // A backlog an operator checked to be real, and one avatar that is in use
        var storage = new FakeAvatarStorage();
        var user = await CreateUser(avatarId: Guid.CreateVersion7());
        var current = storage.Add(user.Id, user.AvatarId!.Value, Old);
        for (var i = 0; i < 30; i++) storage.Add(Guid.CreateVersion7(), Guid.CreateVersion7(), Old);

        await using var scope = Factory.Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<DeleteOrphanedAvatarsJob>(scope.ServiceProvider, storage, new AvatarOptions { AllowMassOrphanDeletion = true });
        var deleted = await job.Execute();

        await Assert.That(deleted).IsEqualTo(30);
        await Assert.That(storage.Keys).IsEquivalentTo([current]);
    }

    [Test]
    public async Task DeleteOrphanedAvatars_WithoutABucket_DoesNothing()
    {
        // The host under test has no avatar storage configured, so this is the storage it registered
        await using var scope = Factory.Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<DeleteOrphanedAvatarsJob>(scope.ServiceProvider);

        await Assert.That(await job.Execute()).IsEqualTo(0);
    }

    [Test]
    public async Task DeleteDeactivatedAccounts_DeletesTheirAvatars()
    {
        var storage = new FakeAvatarStorage();

        var expired = await CreateUser(avatarId: Guid.CreateVersion7());
        var recent = await CreateUser(avatarId: Guid.CreateVersion7());
        var expiredAvatar = storage.Add(expired.Id, expired.AvatarId!.Value, Old);
        var recentAvatar = storage.Add(recent.Id, recent.AvatarId!.Value, Old);

        await using (var db = await Factory.DbContextFactory.CreateDbContextAsync())
        {
            db.UserDeactivations.Add(new UserDeactivation { DeactivatedUserId = expired.Id, DeactivatedByUserId = expired.Id, DeleteLater = true, CreatedAt = DateTime.UtcNow - Duration.DeactivatedAccountRetentionTime - TimeSpan.FromHours(1) });
            db.UserDeactivations.Add(new UserDeactivation { DeactivatedUserId = recent.Id, DeactivatedByUserId = recent.Id, DeleteLater = true, CreatedAt = DateTime.UtcNow - TimeSpan.FromHours(1) });
            await db.SaveChangesAsync();
        }

        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var job = ActivatorUtilities.CreateInstance<DeleteDeactivatedAccounts>(scope.ServiceProvider, storage);
            await job.Execute();
        }

        await using var verify = await Factory.DbContextFactory.CreateDbContextAsync();
        await Assert.That(await verify.Users.AnyAsync(x => x.Id == expired.Id)).IsFalse();
        await Assert.That(await verify.Users.AnyAsync(x => x.Id == recent.Id)).IsTrue();
        await Assert.That(storage.Keys).DoesNotContain(expiredAvatar);
        await Assert.That(storage.Keys).Contains(recentAvatar);
    }

    private async Task<int> RunOrphanJob(FakeAvatarStorage storage)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<DeleteOrphanedAvatarsJob>(scope.ServiceProvider, storage);
        return await job.Execute();
    }

    private async Task<User> CreateUser(Guid? avatarId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var user = new User
        {
            Id = Guid.CreateVersion7(),
            Name = $"avatar{suffix}",
            Email = $"avatar-{suffix}@test.org",
            PasswordHash = null,
            ActivatedAt = DateTime.UtcNow,
            AvatarId = avatarId
        };

        await using var db = await Factory.DbContextFactory.CreateDbContextAsync();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }
}
