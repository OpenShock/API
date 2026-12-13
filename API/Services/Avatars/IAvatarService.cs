using OpenShock.Common.Results;

namespace OpenShock.API.Services.Avatars;

/// <summary>The image a user uploaded to be shown for them.</summary>
public interface IAvatarService
{
    /// <summary>
    /// Makes <paramref name="image"/> the avatar of <paramref name="userId"/>, in place of any they had.
    /// </summary>
    /// <returns>
    /// The new avatar, that this instance takes no avatars, what is wrong with the image, that too many
    /// avatars are being processed to take this one now, or that there is no such user.
    /// </returns>
    Task<Union8<AvatarSet, AvatarsDisabled, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy, NotFound>> SetAvatarAsync(Guid userId, byte[] image, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the avatar of <paramref name="userId"/>, who is shown their Gravatar or the OpenShock icon
    /// again. Succeeds when they had none.
    /// </summary>
    /// <param name="userId"/>
    /// <param name="actorId">Who removes it: the user themselves, or a moderator.</param>
    /// <param name="reason">Why, when a moderator removes it. Goes into the user's audit log.</param>
    /// <param name="cancellationToken"/>
    Task<SuccessOrNotFound> RemoveAvatarAsync(Guid userId, Guid actorId, string? reason = null, CancellationToken cancellationToken = default);
}

public sealed class AvatarSet(Uri imageUrl)
{
    public Uri ImageUrl { get; } = imageUrl;
}

public sealed class AvatarsDisabled;
