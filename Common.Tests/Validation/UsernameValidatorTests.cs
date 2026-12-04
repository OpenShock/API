using OpenShock.Common.Results;
using OpenShock.Common.Validation;

namespace OpenShock.Common.Tests.Validation;

internal sealed class UsernameValidatorTests
{
    [Test]
    [Arguments("TestUser123")]
    [Arguments("abc")]                                  // HardLimits.UsernameMinLength = 3
    [Arguments("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]     // HardLimits.UsernameMaxLength = 32
    [Arguments("test-user_123")]
    [Arguments("test.user")]
    [Arguments("test user")]                            // only leading/trailing whitespace is rejected
    public async Task Validate_Accepts(string username)
    {
        await Assert.That(UsernameValidator.Validate(username) is Success).IsTrue();
    }

    [Test]
    [Arguments("ab", UsernameErrorType.TooShort)]
    [Arguments("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", UsernameErrorType.TooLong)]
    [Arguments(" TestUser123", UsernameErrorType.StartOrEndWithWhitespace)]
    [Arguments("TestUser123 ", UsernameErrorType.StartOrEndWithWhitespace)]
    [Arguments("\tTestUser", UsernameErrorType.StartOrEndWithWhitespace)]
    [Arguments("test@domain.com", UsernameErrorType.ResembleEmail)]
    [Arguments("TestUser\U0001F600", UsernameErrorType.ObnoxiousCharacters)]   // emoji
    [Arguments("test\u200Duser", UsernameErrorType.ObnoxiousCharacters)]       // zero-width joiner
    [Arguments("test\u202Euser", UsernameErrorType.ObnoxiousCharacters)]       // right-to-left override
    public async Task Validate_Rejects(string username, UsernameErrorType expected)
    {
        var result = UsernameValidator.Validate(username);

        await Assert.That(result is UsernameError).IsTrue();
        await Assert.That(((UsernameError)result.Value!).Type).IsEqualTo(expected);
    }
}
