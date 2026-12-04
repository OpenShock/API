using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class StringUtilsTests
{
    [Test]
    [Arguments("hello", 10, "hello")]           // shorter than max
    [Arguments("hello", 5, "hello")]            // exactly max
    [Arguments("hello world", 5, "hello")]
    [Arguments("hello", 0, "")]
    [Arguments("abc\U0001F600", 4, "abc")]       // cut inside a surrogate pair drops the whole pair
    [Arguments("abc\U0001F600def", 5, "abc\U0001F600")] // cut right after a pair keeps it
    public async Task Truncate(string input, int maxLength, string expected)
    {
        await Assert.That(input.Truncate(maxLength)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("1")]
    [Arguments("true")]
    [Arguments("TRUE")]
    [Arguments("Yes")]
    [Arguments("  true \t")]
    public async Task IsTruthy_TruthyValues_ReturnsTrue(string value)
    {
        await Assert.That(StringUtils.IsTruthy(value)).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("false")]
    [Arguments("no")]
    [Arguments("on")]
    [Arguments("11")]
    [Arguments("truthy")]
    public async Task IsTruthy_AnythingElse_ReturnsFalse(string? value)
    {
        await Assert.That(StringUtils.IsTruthy(value)).IsFalse();
    }
}
