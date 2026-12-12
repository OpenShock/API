using OpenShock.Common.Results;

namespace OpenShock.API.Services.Avatars;

/// <summary>
/// Turns an image a user uploaded into the image stored as their avatar, with nothing left of the upload
/// but its pixels: a square WebP of at most <see cref="OpenShock.Common.Constants.ApiHardLimits.AvatarSize"/>
/// pixels a side, or for an animation (GIF, animated PNG, animated WebP) a square animated WebP of at most
/// <see cref="OpenShock.Common.Constants.ApiHardLimits.AvatarAnimatedSize"/>.
/// </summary>
public interface IAvatarImageProcessor
{
    /// <summary>
    /// Throws when the processor itself fails, which is not the uploader's doing. What is wrong with the
    /// upload comes back as one of the cases, and so does having too many uploads to process at once.
    /// </summary>
    Task<Union6<ProcessedAvatar, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy>> ProcessAsync(byte[] image, CancellationToken cancellationToken = default);
}

public sealed class ProcessedAvatar(byte[] image, string contentType)
{
    public byte[] Image { get; } = image;

    /// <summary><c>image/webp</c>.</summary>
    public string ContentType { get; } = contentType;
}

/// <summary>Not a PNG, JPEG, GIF or WebP image, or one that cannot be decoded.</summary>
public sealed class InvalidImage;

/// <summary>More pixels per side than <see cref="OpenShock.Common.Constants.ApiHardLimits.AvatarUploadMaxDimension"/>.</summary>
public sealed class ImageDimensionsTooLarge;

/// <summary>More bytes than <see cref="OpenShock.Common.Constants.ApiHardLimits.AvatarUploadMaxBytes"/>.</summary>
public sealed class ImageTooLarge;

/// <summary>An animation with too many frames, or one that is still too large once it is avatar-sized.</summary>
public sealed class AnimationTooLarge;

/// <summary>Too many avatars are being processed already. Nothing is wrong with the upload: it can be sent again.</summary>
public sealed class AvatarProcessorBusy(TimeSpan retryAfter)
{
    /// <summary>A guess at when there is room again, from how many are waiting and how long the last ones took.</summary>
    public TimeSpan RetryAfter { get; } = retryAfter;
}
