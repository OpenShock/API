using System.Net;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class AvatarError
{
    public static OpenShockProblem Disabled => new("Avatar.Disabled", "Avatar uploads are not available on this instance", HttpStatusCode.ServiceUnavailable);

    public static OpenShockProblem InvalidImage => new("Avatar.InvalidImage", "The file is not an image that can be used as an avatar", HttpStatusCode.BadRequest, "Avatars must be a PNG, JPEG, GIF or WebP image");

    public static OpenShockProblem DimensionsTooLarge => new("Avatar.DimensionsTooLarge", "The image has too many pixels", HttpStatusCode.BadRequest, $"Avatars can be at most {ApiHardLimits.AvatarUploadMaxDimension} pixels wide and high");

    public static OpenShockProblem AnimationTooLarge => new("Avatar.AnimationTooLarge", "The animation is too long or too large", HttpStatusCode.BadRequest, "Animated avatars can have at most 250 frames, fewer when the frames are large, and must stay under 8 MiB once scaled down");

    public static OpenShockProblem Busy => new("Avatar.Busy", "Too many avatars are being processed right now", HttpStatusCode.ServiceUnavailable, "Nothing is wrong with the file. Try again in a few seconds");

    public static OpenShockProblem TooLarge => new("Avatar.TooLarge", "The file is too large", HttpStatusCode.RequestEntityTooLarge, $"Avatars can be at most {ApiHardLimits.AvatarUploadMaxBytes / (1024 * 1024)} MiB");
}
