using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class GravatarUtilsTests
{
    private const string DefaultImageQuery = "?d=https%3a%2f%2fopenshock.org%2fbranding%2fIcon%2fIcon512.webp";

    [Test]
    public async Task GuestImageUrl_IsZeroHashWithDefaultImage()
    {
        await Assert.That(GravatarUtils.GuestImageUrl.AbsoluteUri)
            .IsEqualTo("https://www.gravatar.com/avatar/0" + DefaultImageQuery);
    }

    [Test]
    public async Task GetUserImageUrl_IsSha256OfEmailWithDefaultImage()
    {
        // SHA-256 of "test@example.com"
        await Assert.That(GravatarUtils.GetUserImageUrl("test@example.com").AbsoluteUri)
            .IsEqualTo("https://www.gravatar.com/avatar/973dfe463ec85785f5f95af5ba3906eedb2d931c24e69824a89ea65dba4e813b" + DefaultImageQuery);
    }
}
