using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Utils;

namespace OpenShock.API.IntegrationTests;

/// <summary>
/// Stands in for the bucket, so that the tests can see what the API wrote to it and deleted from it. The
/// avatar processor is the real one.
/// </summary>
public sealed class InMemoryAvatarStorage : IAvatarStorage
{
    private readonly ConcurrentDictionary<string, (byte[] Image, string ContentType)> _objects = new();

    public bool IsConfigured => true;

    public Task PutAsync(Guid userId, Guid avatarId, byte[] image, string contentType, CancellationToken cancellationToken = default)
    {
        _objects[UserImageUrls.GetAvatarObjectKey(userId, avatarId)] = (image, contentType);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid userId, Guid avatarId, CancellationToken cancellationToken = default)
    {
        _objects.TryRemove(UserImageUrls.GetAvatarObjectKey(userId, avatarId), out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredAvatarObject> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        foreach (var key in _objects.Keys) yield return new StoredAvatarObject(key, DateTime.UtcNow);
    }

    /// <summary>The object behind an avatar URL the API handed out, or null if the bucket has none.</summary>
    public byte[]? Get(Uri imageUrl)
        => _objects.TryGetValue(imageUrl.AbsolutePath.TrimStart('/'), out var stored) ? stored.Image : null;

    /// <summary>The content type the object behind an avatar URL was stored with.</summary>
    public string? GetContentType(Uri imageUrl)
        => _objects.TryGetValue(imageUrl.AbsolutePath.TrimStart('/'), out var stored) ? stored.ContentType : null;

    /// <summary>The keys of everything stored for a user.</summary>
    public string[] KeysOf(Guid userId)
        => _objects.Keys.Where(key => key.Contains($"/{userId:N}/", StringComparison.Ordinal)).ToArray();
}
