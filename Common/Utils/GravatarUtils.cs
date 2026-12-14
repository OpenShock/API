using System.Web;

namespace OpenShock.Common.Utils;

public static class GravatarUtils
{
    /// <summary>The OpenShock icon, which Gravatar answers with for an address it has no image for.</summary>
    public static readonly Uri DefaultImage = new("https://openshock.org/branding/Icon/Icon512.webp");

    private static readonly string DefaultImageUrl = HttpUtility.UrlEncode(DefaultImage.AbsoluteUri);

    private static Uri GetImageUrl(string id) => new($"https://www.gravatar.com/avatar/{id}?d={DefaultImageUrl}");

    public static readonly Uri GuestImageUrl = GetImageUrl("0");

    public static Uri GetUserImageUrl(string email) => GetImageUrl(HashingUtils.HashSha256(email));
}
