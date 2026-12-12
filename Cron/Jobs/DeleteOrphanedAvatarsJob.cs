using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Utils;
using OpenShock.Cron.Attributes;

namespace OpenShock.Cron.Jobs;

/// <summary>
/// Deletes the avatars in the bucket that no user points at. Every path that replaces or removes an avatar,
/// or deletes an account, deletes the object itself, but only once the change is made, and that last step
/// can fail: then the object is still there, for anyone who kept its URL. This catches those.
/// </summary>
[CronJob("0 3 * * 0")] // Every Sunday at 03:00 (https://crontab.guru/)
public sealed class DeleteOrphanedAvatarsJob
{
    /// <summary>How many objects are checked against the database at once.</summary>
    private const int BatchSize = 500;

    /// <summary>
    /// With at least this many avatars in the bucket, finding more than half of them orphaned is taken as
    /// this host being pointed at the wrong bucket or the wrong database, and nothing is deleted. A backlog
    /// that large can also be real, after deletions failed for a while: once that is checked,
    /// <see cref="AvatarOptions.AllowMassOrphanDeletion"/> lets a run through.
    /// </summary>
    private const int MassDeletionGuardMinimum = 20;

    private readonly OpenShockContext _db;
    private readonly IAvatarStorage _avatarStorage;
    private readonly AvatarOptions _options;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DeleteOrphanedAvatarsJob> _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="db"/>
    /// <param name="avatarStorage"/>
    /// <param name="options"/>
    /// <param name="lifetime">Its stopping token cancels the job when the server shuts down.</param>
    /// <param name="logger"/>
    public DeleteOrphanedAvatarsJob(OpenShockContext db, IAvatarStorage avatarStorage, AvatarOptions options, IHostApplicationLifetime lifetime, ILogger<DeleteOrphanedAvatarsJob> logger)
    {
        _db = db;
        _avatarStorage = avatarStorage;
        _options = options;
        _lifetime = lifetime;
        _logger = logger;
    }

    public async Task<int> Execute()
    {
        // An instance without avatars has no bucket to go over.
        if (!_avatarStorage.IsConfigured) return 0;

        var cancellationToken = _lifetime.ApplicationStopping;
        var newestConsidered = DateTime.UtcNow - Duration.AvatarOrphanGracePeriod;

        var avatarCount = 0;
        var orphans = new List<StoredAvatar>();
        var batch = new List<StoredAvatar>(BatchSize);

        await foreach (var stored in _avatarStorage.ListAsync(cancellationToken))
        {
            // Something else that lives under the same prefix. Not ours to judge.
            if (!UserImageUrls.TryParseAvatarObjectKey(stored.Key, out var userId, out var avatarId)) continue;

            avatarCount++;

            // Possibly an upload that is still on its way, see AvatarOrphanGracePeriod.
            if (stored.LastModifiedUtc > newestConsidered) continue;

            batch.Add(new StoredAvatar(userId, avatarId));
            if (batch.Count < BatchSize) continue;

            orphans.AddRange(await FindOrphansAsync(batch, cancellationToken));
            batch.Clear();
        }

        orphans.AddRange(await FindOrphansAsync(batch, cancellationToken));

        if (avatarCount >= MassDeletionGuardMinimum && orphans.Count > avatarCount / 2)
        {
            if (!_options.AllowMassOrphanDeletion)
            {
                _logger.LogError(
                    "{orphanCount} of the {avatarCount} avatars in the bucket belong to no user. That many is more likely this host pointing at the wrong bucket or database than leftovers, so none were deleted. If the bucket and the database are the right ones, set {section}:AllowMassOrphanDeletion to true until they are gone",
                    orphans.Count, avatarCount, AvatarOptions.SectionName);
                return 0;
            }

            _logger.LogWarning(
                "{orphanCount} of the {avatarCount} avatars in the bucket belong to no user, and are deleted because {section}:AllowMassOrphanDeletion is set. Turn it off again afterwards",
                orphans.Count, avatarCount, AvatarOptions.SectionName);
        }

        foreach (var orphan in orphans)
        {
            await _avatarStorage.DeleteAsync(orphan.UserId, orphan.AvatarId, cancellationToken);
        }

        _logger.LogInformation("Deleted {orphanCount} orphaned avatars out of {avatarCount} in the bucket", orphans.Count, avatarCount);

        return orphans.Count;
    }

    /// <summary>
    /// Those of <paramref name="avatars"/> whose user is gone or points at another avatar, or at none.
    /// </summary>
    private async Task<List<StoredAvatar>> FindOrphansAsync(List<StoredAvatar> avatars, CancellationToken cancellationToken)
    {
        if (avatars.Count == 0) return [];

        var userIds = avatars.Select(x => x.UserId).Distinct().ToArray();

        // Read from the primary: a replica that is behind could show a user without the avatar they just got.
        var current = await _db.Users
            .AsNoTracking()
            .Where(x => userIds.Contains(x.Id) && x.AvatarId != null)
            .Select(x => new { x.Id, AvatarId = x.AvatarId!.Value })
            .ToDictionaryAsync(x => x.Id, x => x.AvatarId, cancellationToken);

        return avatars
            .Where(x => !current.TryGetValue(x.UserId, out var currentAvatarId) || currentAvatarId != x.AvatarId)
            .ToList();
    }

    private sealed record StoredAvatar(Guid UserId, Guid AvatarId);
}
