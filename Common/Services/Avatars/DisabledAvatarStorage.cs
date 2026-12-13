namespace OpenShock.Common.Services.Avatars;

/// <summary>The <see cref="IAvatarStorage"/> of a host that was given no bucket.</summary>
public sealed class DisabledAvatarStorage : IAvatarStorage
{
    public bool IsConfigured => false;

    public Task PutAsync(Guid userId, Guid avatarId, byte[] image, string contentType, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Avatar storage is not configured (OpenShock:Avatars:S3).");

    public Task DeleteAsync(Guid userId, Guid avatarId, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Avatar storage is not configured (OpenShock:Avatars:S3).");

    public IAsyncEnumerable<StoredAvatarObject> ListAsync(CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("Avatar storage is not configured (OpenShock:Avatars:S3).");
}
