namespace OpenShock.Common.Utils;

/// <summary>
/// The URL of the image shown for a user: the avatar they uploaded, or while they have none the OpenShock
/// icon, or their Gravatar if they asked for that and the instance allows it.
/// </summary>
/// <remarks>
/// Where avatars are served from, and whether Gravatar is used, is the same for a whole process and is set once while the host starts
/// (<c>RegisterAvatarOptions</c>), which is why this is static. Image URLs are built inside query
/// projections and in response models, where no service can be injected.
/// </remarks>
public static class UserImageUrls
{
    private static Uri? _avatarBaseUrl;
    private static string _keyPrefix = string.Empty;
    private static bool _gravatarEnabled = true;

    /// <summary>
    /// Sets where avatars are served from and whether Gravatar is used at all. A host that never calls this
    /// links to no avatars, as does one that calls it with <paramref name="publicBaseUrl"/> null: every user
    /// is then shown the OpenShock icon, or their Gravatar if they asked for that.
    /// </summary>
    public static void Configure(Uri? publicBaseUrl, string keyPrefix, bool gravatarEnabled = true)
    {
        _keyPrefix = keyPrefix;
        _gravatarEnabled = gravatarEnabled;

        // Uri combines relative to the last slash, so without a trailing one the base's last segment is dropped.
        _avatarBaseUrl = publicBaseUrl is null || publicBaseUrl.AbsoluteUri.EndsWith('/')
            ? publicBaseUrl
            : new Uri(publicBaseUrl.AbsoluteUri + "/");
    }

    /// <summary>
    /// The key of a user's avatar in the bucket. The user's id comes first so that everything one account
    /// ever stored sits under one prefix. There is no file extension: the object's content type says that
    /// it is a WebP, and a link needs nothing but the id.
    /// </summary>
    public static string GetAvatarObjectKey(Guid userId, Guid avatarId) => $"{_keyPrefix}{userId:N}/{avatarId:N}";

    /// <summary>What every avatar's key starts with. Empty when avatars sit at the bucket's root.</summary>
    public static string AvatarKeyPrefix => _keyPrefix;

    /// <summary>
    /// Reads back what <see cref="GetAvatarObjectKey"/> wrote. False for a key that is not an avatar's,
    /// which a bucket shared with other things will have.
    /// </summary>
    public static bool TryParseAvatarObjectKey(string key, out Guid userId, out Guid avatarId)
    {
        userId = default;
        avatarId = default;

        if (!key.StartsWith(_keyPrefix, StringComparison.Ordinal)) return false;

        var name = key.AsSpan(_keyPrefix.Length);
        var separator = name.IndexOf('/');
        if (separator < 0) return false;

        return Guid.TryParseExact(name[..separator], "N", out userId)
            && Guid.TryParseExact(name[(separator + 1)..], "N", out avatarId);
    }

    /// <summary>
    /// The image shown for someone who is not a user: a guest of a public share, or an account that was deleted.
    /// </summary>
    public static Uri GuestImageUrl => GravatarUtils.DefaultImage;

    /// <summary>
    /// The avatar named by <paramref name="avatarId"/>. When the user has none, or this host does not know
    /// where avatars are served from: the Gravatar of <paramref name="email"/> if both the user
    /// (<paramref name="useGravatar"/>) and the instance want that, and the OpenShock icon otherwise.
    /// </summary>
    public static Uri GetUserImageUrl(Guid userId, string email, Guid? avatarId, bool useGravatar)
    {
        if (avatarId is Guid id && _avatarBaseUrl is not null)
        {
            return new Uri(_avatarBaseUrl, GetAvatarObjectKey(userId, id));
        }

        return useGravatar && _gravatarEnabled ? GravatarUtils.GetUserImageUrl(email) : GravatarUtils.DefaultImage;
    }
}
