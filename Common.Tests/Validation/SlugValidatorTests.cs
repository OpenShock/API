using OpenShock.Common.Constants;
using OpenShock.Common.Validation;

namespace OpenShock.Common.Tests.Validation;

internal sealed class SlugValidatorTests
{
    [Test]
    [Arguments("ab")]
    [Arguments("fun-times")]
    [Arguments("a1-b2-c3")]
    [Arguments("123")]
    public async Task IsValid_LowercaseAlphanumericWithSingleHyphens_ReturnsTrue(string slug)
    {
        await Assert.That(SlugValidator.IsValid(slug)).IsTrue();
    }

    [Test]
    [Arguments("a")]
    [Arguments("-abc")]
    [Arguments("abc-")]
    [Arguments("a--b")]
    [Arguments("with space")]
    [Arguments("emojié")]
    [Arguments("Upper")]
    [Arguments("a_b")]
    [Arguments("a/b")]
    public async Task IsValid_Invalid_ReturnsFalse(string slug)
    {
        await Assert.That(SlugValidator.IsValid(slug)).IsFalse();
    }

    [Test]
    public async Task IsValid_LengthBounds()
    {
        await Assert.That(SlugValidator.IsValid(new string('a', ApiHardLimits.PublicShareSlugMaxLength))).IsTrue();
        await Assert.That(SlugValidator.IsValid(new string('a', ApiHardLimits.PublicShareSlugMaxLength + 1))).IsFalse();
        await Assert.That(SlugValidator.IsValid("")).IsFalse();
    }
}
