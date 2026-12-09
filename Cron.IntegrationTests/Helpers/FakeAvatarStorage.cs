using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Utils;

namespace OpenShock.Cron.IntegrationTests.Helpers;

/// <summary>A bucket a test fills by hand, to see what a job deletes from it.</summary>
public sealed class FakeAvatarStorage : IAvatarStorage
{
    private readonly ConcurrentDictionary<string, DateTime> _objects = new();

    public bool IsConfigured => true;

    public IReadOnlyCollection<string> Keys => _objects.Keys.ToArray();

    /// <summary>Puts an avatar in the bucket that was written <paramref name="age"/> ago, and returns its key.</summary>
    public string Add(Guid userId, Guid avatarId, TimeSpan age)
    {
        var key = UserImageUrls.GetAvatarObjectKey(userId, avatarId);
        _objects[key] = DateTime.UtcNow - age;
        return key;
    }

    /// <summary>Puts something in the bucket that is not an avatar.</summary>
    public void AddOther(string key, TimeSpan age) => _objects[key] = DateTime.UtcNow - age;

    public Task PutAsync(Guid userId, Guid avatarId, byte[] image, string contentType, CancellationToken cancellationToken = default)
    {
        Add(userId, avatarId, TimeSpan.Zero);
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
        foreach (var (key, lastModified) in _objects) yield return new StoredAvatarObject(key, lastModified);
    }
}
