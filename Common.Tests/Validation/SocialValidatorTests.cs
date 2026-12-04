using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.Common.Validation;

namespace OpenShock.Common.Tests.Validation;

internal sealed class SocialValidatorTests
{
    private static bool IsValid(SocialPlatform platform, string value)
        => SocialValidator.IsValid(new UserProfileSocial { Platform = platform, Value = value });

    [Test]
    [Arguments(SocialPlatform.Website, "https://example.org")]
    [Arguments(SocialPlatform.Website, "http://example.org/page")]
    [Arguments(SocialPlatform.Bluesky, "someone.bsky.social")]
    [Arguments(SocialPlatform.Discord, "someone")]
    public async Task IsValid_Valid_ReturnsTrue(SocialPlatform platform, string value)
    {
        await Assert.That(IsValid(platform, value)).IsTrue();
    }

    [Test]
    [Arguments(SocialPlatform.Website, "javascript:alert(1)")]
    [Arguments(SocialPlatform.Website, "ftp://example.org")]
    [Arguments(SocialPlatform.Website, "not a url")]
    [Arguments(SocialPlatform.Website, "example.org")]
    [Arguments(SocialPlatform.Discord, "has space")]
    [Arguments(SocialPlatform.X, "https://x.com/someone")]
    [Arguments(SocialPlatform.GitHub, "someone/repo")]
    [Arguments(SocialPlatform.Reddit, "some\\one")]
    [Arguments(SocialPlatform.Twitch, "tab\tname")]
    [Arguments(SocialPlatform.Twitch, "")]
    public async Task IsValid_Invalid_ReturnsFalse(SocialPlatform platform, string value)
    {
        await Assert.That(IsValid(platform, value)).IsFalse();
    }

    [Test]
    public async Task IsValid_UndefinedPlatform_ReturnsFalse()
    {
        await Assert.That(IsValid((SocialPlatform)999, "someone")).IsFalse();
    }

    [Test]
    public async Task IsValid_ValueLength()
    {
        await Assert.That(IsValid(SocialPlatform.Discord, new string('a', ApiHardLimits.UserProfileSocialValueMaxLength))).IsTrue();
        await Assert.That(IsValid(SocialPlatform.Discord, new string('a', ApiHardLimits.UserProfileSocialValueMaxLength + 1))).IsFalse();
    }
}
