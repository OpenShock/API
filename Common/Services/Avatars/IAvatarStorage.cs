namespace OpenShock.Common.Services.Avatars;

/// <summary>
/// The bucket the avatars users uploaded are kept in. Objects are named by
/// <see cref="OpenShock.Common.Utils.UserImageUrls.GetAvatarObjectKey"/>.
/// </summary>
public interface IAvatarStorage
{
    /// <summary>
    /// False on a host that was given no bucket. <see cref="PutAsync"/> and <see cref="DeleteAsync"/> throw
    /// there, so check this first.
    /// </summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Stores an avatar, which must already be what the avatar processor produced. Browsers are told
    /// <paramref name="contentType"/> when they load it, which is all that says what kind of image it is.
    /// </summary>
    Task PutAsync(Guid userId, Guid avatarId, byte[] image, string contentType, CancellationToken cancellationToken = default);

    /// <summary>Deletes an avatar. Deleting one that is not there succeeds.</summary>
    Task DeleteAsync(Guid userId, Guid avatarId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Everything in the bucket whose key starts with the avatar key prefix. Not all of it need be an
    /// avatar: <see cref="OpenShock.Common.Utils.UserImageUrls.TryParseAvatarObjectKey"/> tells.
    /// </summary>
    IAsyncEnumerable<StoredAvatarObject> ListAsync(CancellationToken cancellationToken = default);
}

public sealed class StoredAvatarObject(string key, DateTime lastModifiedUtc)
{
    public string Key { get; } = key;

    /// <summary>When the object was written.</summary>
    public DateTime LastModifiedUtc { get; } = lastModifiedUtc;
}
