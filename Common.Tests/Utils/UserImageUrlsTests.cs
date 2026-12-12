using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

// Where avatars are served from is set once per process, so these take turns
[NotInParallel(nameof(UserImageUrls))]
public sealed class UserImageUrlsTests
{
    private static readonly Guid UserId = Guid.Parse("0198a3e2-7c11-7abc-8def-0123456789ab");
    private static readonly Guid AvatarId = Guid.Parse("0198a3e2-9d22-7abc-8def-ba9876543210");

    [After(Test)]
    public void Reset() => UserImageUrls.Configure(null, string.Empty);

    [Test]
    public async Task WithAnAvatar_LinksToTheBucket()
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), "avatars/");

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", AvatarId, useGravatar: false).AbsoluteUri)
            .IsEqualTo("https://cdn.example.org/avatars/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210");
    }

    [Test]
    [Arguments("https://cdn.example.org/files")]
    [Arguments("https://cdn.example.org/files/")]
    public async Task BaseUrlWithAPath_KeepsThePath(string baseUrl)
    {
        UserImageUrls.Configure(new Uri(baseUrl), "avatars/");

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", AvatarId, useGravatar: false).AbsoluteUri)
            .IsEqualTo("https://cdn.example.org/files/avatars/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210");
    }

    [Test]
    public async Task EmptyKeyPrefix_PutsAvatarsAtTheRoot()
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), string.Empty);

        await Assert.That(UserImageUrls.GetAvatarObjectKey(UserId, AvatarId))
            .IsEqualTo("0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210");
        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", AvatarId, useGravatar: false).AbsoluteUri)
            .IsEqualTo("https://cdn.example.org/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210");
    }

    [Test]
    [Arguments("avatars/")]
    [Arguments("")]
    public async Task ObjectKey_IsReadBack(string keyPrefix)
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), keyPrefix);

        var parsed = UserImageUrls.TryParseAvatarObjectKey(UserImageUrls.GetAvatarObjectKey(UserId, AvatarId), out var userId, out var avatarId);

        await Assert.That(parsed).IsTrue();
        await Assert.That(userId).IsEqualTo(UserId);
        await Assert.That(avatarId).IsEqualTo(AvatarId);
    }

    [Test]
    [Arguments("other/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210")] // Another prefix
    [Arguments("avatars/0198a3e27c117abc8def0123456789ab")] // No avatar id
    [Arguments("avatars/0198a3e27c117abc8def0123456789ab/readme.txt")]
    [Arguments("avatars/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210.webp")]
    [Arguments("avatars/0198a3e27c117abc8def0123456789ab/0198a3e29d227abc8defba9876543210/more")]
    [Arguments("avatars/0198a3e2-7c11-7abc-8def-0123456789ab/0198a3e29d227abc8defba9876543210")] // Not how ids are written
    public async Task KeyThatIsNotAnAvatars_IsNotReadBack(string key)
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), "avatars/");

        await Assert.That(UserImageUrls.TryParseAvatarObjectKey(key, out _, out _)).IsFalse();
    }

    [Test]
    public async Task WithoutAnAvatar_LinksToTheOpenShockIcon()
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), "avatars/");

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", avatarId: null, useGravatar: false))
            .IsEqualTo(GravatarUtils.DefaultImage);
    }

    [Test]
    public async Task WithoutAnAvatar_HavingAskedForGravatar_LinksToGravatar()
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), "avatars/");

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", avatarId: null, useGravatar: true))
            .IsEqualTo(GravatarUtils.GetUserImageUrl("test@example.com"));
    }

    [Test]
    public async Task WithoutAnAvatar_OnAnInstanceWithoutGravatar_LinksToTheOpenShockIcon()
    {
        UserImageUrls.Configure(new Uri("https://cdn.example.org"), "avatars/", gravatarEnabled: false);

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", avatarId: null, useGravatar: true))
            .IsEqualTo(GravatarUtils.DefaultImage);
    }

    [Test]
    public async Task WithAnAvatar_OnAHostThatServesNone_FallsBackLikeAUserWithoutOne()
    {
        UserImageUrls.Configure(null, "avatars/");

        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", AvatarId, useGravatar: true))
            .IsEqualTo(GravatarUtils.GetUserImageUrl("test@example.com"));
        await Assert.That(UserImageUrls.GetUserImageUrl(UserId, "test@example.com", AvatarId, useGravatar: false))
            .IsEqualTo(GravatarUtils.DefaultImage);
    }

    [Test]
    public async Task Guests_AreShownTheOpenShockIcon()
    {
        await Assert.That(UserImageUrls.GuestImageUrl).IsEqualTo(GravatarUtils.DefaultImage);
    }
}
