using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Results;
using OpenShock.Common.Services.Audit;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Utils;

namespace OpenShock.API.Services.Avatars;

public sealed class AvatarService : IAvatarService
{
    private readonly OpenShockContext _db;
    private readonly AvatarOptions _options;
    private readonly IAvatarImageProcessor _processor;
    private readonly IAvatarStorage _storage;
    private readonly IAuditService _auditService;
    private readonly ILogger<AvatarService> _logger;

    public AvatarService(OpenShockContext db, AvatarOptions options, IAvatarImageProcessor processor, IAvatarStorage storage, IAuditService auditService, ILogger<AvatarService> logger)
    {
        _db = db;
        _options = options;
        _processor = processor;
        _storage = storage;
        _auditService = auditService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<Union8<AvatarSet, AvatarsDisabled, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy, NotFound>> SetAvatarAsync(Guid userId, byte[] image, CancellationToken cancellationToken = default)
    {
        if (!_options.CanStore) return new AvatarsDisabled();

        var processed = await _processor.ProcessAsync(image, cancellationToken);
        ProcessedAvatar avatar;
        switch (processed)
        {
            case ProcessedAvatar processedAvatar:
                avatar = processedAvatar;
                break;
            case InvalidImage invalidImage:
                return invalidImage;
            case ImageDimensionsTooLarge dimensionsTooLarge:
                return dimensionsTooLarge;
            case ImageTooLarge tooLarge:
                return tooLarge;
            case AnimationTooLarge animationTooLarge:
                return animationTooLarge;
            case AvatarProcessorBusy busy:
                return busy;
            default:
                throw new UnreachableException();
        }

        // The object is written before the user points at it, so a URL that is handed out always works.
        // A new id every time: the object behind a URL never changes, and browsers keep it forever.
        var avatarId = Guid.CreateVersion7();
        await _storage.PutAsync(userId, avatarId, avatar.Image, avatar.ContentType, cancellationToken);

        Guid? previousAvatarId;
        try
        {
            var swapped = await SwapAvatarAsync(userId, avatarId, actorId: userId, reason: null, cancellationToken);
            if (swapped is not Swapped swappedAvatar)
            {
                await DeleteObjectAsync(userId, avatarId);
                return new NotFound();
            }

            previousAvatarId = swappedAvatar.PreviousAvatarId;
        }
        catch
        {
            await DeleteUnlessUserPointsAtItAsync(userId, avatarId);
            throw;
        }

        if (previousAvatarId is Guid previous) await DeleteObjectAsync(userId, previous);

        return new AvatarSet(UserImageUrls.GetUserImageUrl(userId, email: string.Empty, avatarId, useGravatar: false));
    }

    /// <inheritdoc />
    public async Task<SuccessOrNotFound> RemoveAvatarAsync(Guid userId, Guid actorId, string? reason = null, CancellationToken cancellationToken = default)
    {
        var swapped = await SwapAvatarAsync(userId, newAvatarId: null, actorId, reason, cancellationToken);
        if (swapped is not Swapped swappedAvatar) return new NotFound();

        if (swappedAvatar.PreviousAvatarId is Guid previous) await DeleteObjectAsync(userId, previous);

        return new Success();
    }

    /// <summary>
    /// Points the user at <paramref name="newAvatarId"/> and says what they pointed at before, as one step:
    /// of two uploads at the same moment, each then sees the other's avatar as the previous one or is seen
    /// as it, and no object is left that nothing points at.
    /// </summary>
    private async Task<Union2<Swapped, NotFound>> SwapAvatarAsync(Guid userId, Guid? newAvatarId, Guid actorId, string? reason, CancellationToken cancellationToken)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        // Holds the row until the commit, so the avatar read below is the one this replaces.
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {userId} FOR UPDATE", cancellationToken);

        var current = await _db.Users
            .AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.AvatarId })
            .FirstOrDefaultAsync(cancellationToken);
        if (current is null) return new NotFound();

        // Removing an avatar that is not there changes nothing, and is not worth a line in the audit log.
        if (current.AvatarId is null && newAvatarId is null) return new Swapped(null);

        await _db.Users
            .Where(x => x.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvatarId, newAvatarId), cancellationToken);

        await _auditService.LogAsync(
            userId,
            action: newAvatarId is null ? AuditAction.AvatarRemoved : AuditAction.AvatarChanged,
            actorId: actorId,
            reason: reason,
            cancellationToken: cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new Swapped(current.AvatarId);
    }

    /// <summary>
    /// Cleans up the object written for an upload whose database change threw. A commit that throws may
    /// still have gone through, so the object is deleted only when the user is seen not to point at it.
    /// When even that cannot be told it stays: the weekly cleanup deletes it if nothing points at it.
    /// </summary>
    private async Task DeleteUnlessUserPointsAtItAsync(Guid userId, Guid avatarId)
    {
        bool isPointedAt;
        try
        {
            isPointedAt = await _db.Users.AsNoTracking().AnyAsync(x => x.Id == userId && x.AvatarId == avatarId, CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not tell whether user [{UserId}] points at avatar [{AvatarId}] after a failed upload. The image stays in the bucket until the next cleanup", userId, avatarId);
            return;
        }

        if (!isPointedAt) await DeleteObjectAsync(userId, avatarId);
    }

    /// <summary>
    /// Deletes an object nothing points at anymore. Not being able to must not fail the request, whose
    /// change is already made, so it is only logged: the object stays in the bucket, reachable by anyone
    /// who kept its URL.
    /// </summary>
    private async Task DeleteObjectAsync(Guid userId, Guid avatarId)
    {
        if (!_storage.IsConfigured)
        {
            _logger.LogError(
                "Avatar [{AvatarId}] of user [{UserId}] was removed, but no avatar storage is configured (OpenShock:Avatars:S3). The image stays in the bucket",
                avatarId, userId);
            return;
        }

        try
        {
            // Not cancelled with the request: the user leaving must not leave the object behind.
            await _storage.DeleteAsync(userId, avatarId, CancellationToken.None);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to delete avatar [{AvatarId}] of user [{UserId}]. The image stays in the bucket", avatarId, userId);
        }
    }

    private sealed class Swapped(Guid? previousAvatarId)
    {
        public Guid? PreviousAvatarId { get; } = previousAvatarId;
    }
}
