using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Avatars;
using OpenShock.Cron.Attributes;

namespace OpenShock.Cron.Jobs;

/// <summary>
/// Deletes deactivated accounts after a set amount of time
/// </summary>
[CronJob("0 0 * * *")] // Every day at midnight (https://crontab.guru/)
public sealed class DeleteDeactivatedAccounts
{
    private readonly OpenShockContext _db;
    private readonly IAvatarStorage _avatarStorage;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DeleteDeactivatedAccounts> _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="db"/>
    /// <param name="avatarStorage">The avatars of the deleted accounts are deleted from it.</param>
    /// <param name="lifetime">Its stopping token cancels the job when the server shuts down.</param>
    /// <param name="logger"/>
    public DeleteDeactivatedAccounts(OpenShockContext db, IAvatarStorage avatarStorage, IHostApplicationLifetime lifetime, ILogger<DeleteDeactivatedAccounts> logger)
    {
        _db = db;
        _avatarStorage = avatarStorage;
        _lifetime = lifetime;
        _logger = logger;
    }

    public async Task<int> Execute()
    {
        var cancellationToken = _lifetime.ApplicationStopping;
        var earliestCreatedAtUtc = DateTime.UtcNow - Duration.DeactivatedAccountRetentionTime;

        var expired = _db.Users
            .Where(x => x.UserDeactivation != null && x.UserDeactivation.DeleteLater && x.UserDeactivation.CreatedAt <= earliestCreatedAtUtc);

        // Noted before the accounts go, as afterwards nothing says which objects were theirs.
        var avatars = await expired
            .Where(x => x.AvatarId != null)
            .Select(x => new { x.Id, AvatarId = x.AvatarId!.Value })
            .ToArrayAsync(cancellationToken);

        // Run the delete query
        int nDeleted = await expired.ExecuteDeleteAsync(cancellationToken);

        // An account reactivated since the list above was read is still there, and keeps its image.
        var avatarOwnerIds = avatars.Select(x => x.Id).ToArray();
        var stillThere = await _db.Users.Where(x => avatarOwnerIds.Contains(x.Id)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        avatars = avatars.Where(x => !stillThere.Contains(x.Id)).ToArray();

        if (avatars.Length > 0 && !_avatarStorage.IsConfigured)
        {
            _logger.LogError(
                "{avatarCount} of the deleted accounts had an avatar, but this host has no avatar storage configured (OpenShock:Avatars:S3). Their images stay in the bucket",
                avatars.Length);
        }
        else
        {
            foreach (var avatar in avatars)
            {
                try
                {
                    await _avatarStorage.DeleteAsync(avatar.Id, avatar.AvatarId, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The account is gone either way. The weekly cleanup of orphaned avatars deletes it later.
                    _logger.LogError(e, "Failed to delete avatar {avatarId} of deleted account {userId}", avatar.AvatarId, avatar.Id);
                }
            }
        }

        _logger.LogInformation("Deleted {deletedCount} deactivated accounts since {earliestCreatedOnUtc}", nDeleted, earliestCreatedAtUtc);

        return nDeleted;
    }
}
