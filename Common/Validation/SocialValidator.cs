using OpenShock.Common.Constants;
using OpenShock.Common.Models;

namespace OpenShock.Common.Validation;

public static class SocialValidator
{
    public static bool IsValid(UserProfileSocial social)
    {
        if (!Enum.IsDefined(social.Platform)) return false;

        var value = social.Value;
        if (string.IsNullOrEmpty(value) || value.Length > ApiHardLimits.UserProfileSocialValueMaxLength) return false;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return false;

        if (social.Platform == SocialPlatform.Website)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
        }

        // Handles only, the frontend builds the platform URL, so reject anything that looks like a URL or path
        return !value.Contains("://") && !value.Contains('/') && !value.Contains('\\');
    }
}
