using System.Net;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class UserProfileError
{
    public static OpenShockProblem ProfileNotFound => new("UserProfile.NotFound", "Profile not found", HttpStatusCode.NotFound);
    public static OpenShockProblem DefaultPublicShareNotFound => new("UserProfile.DefaultPublicShareNotFound", "Default public share not found", HttpStatusCode.BadRequest, "The default public share does not exist, has expired or does not belong to you");
    public static OpenShockProblem SocialInvalid => new("UserProfile.SocialInvalid", "Invalid social", HttpStatusCode.BadRequest, $"Website socials must be an http(s) URL, all other socials must be a handle without spaces or slashes, up to {ApiHardLimits.UserProfileSocialValueMaxLength} characters");
}
