using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class SignupCodeTests
{
    [Test]
    public async Task Generate_IsTwoGroupsOfFourUppercaseLettersOrDigits()
    {
        for (var i = 0; i < 50; i++)
        {
            await Assert.That(SignupCode.Generate()).Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$");
        }
    }

    // The code is read off a mail and typed in, often on another device: neither the case it is typed in
    // nor a left out dash should make it wrong.
    [Test]
    [Arguments("ABCD-1234", "ABCD-1234")]
    [Arguments("abcd-1234", "ABCD-1234")]
    [Arguments("ABCD1234", "ABCD-1234")]
    [Arguments("abcd1234", "ABCD-1234")]
    [Arguments(" aBcD-12x4 ", "ABCD-12X4")]
    public async Task TryNormalize_AcceptsCodeAsTyped(string typed, string expected)
    {
        await Assert.That(SignupCode.TryNormalize(typed, out var code)).IsTrue();
        await Assert.That(code).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("12")]
    [Arguments("ABCD_1234")]
    [Arguments("ABC-D1234")]
    [Arguments("ABCD-12345")]
    [Arguments("ABCD-12!4")]
    [Arguments("ABCD--234")]
    [Arguments("ÄBCD-1234")]
    public async Task TryNormalize_RejectsWhatIsNotACode(string? typed)
    {
        await Assert.That(SignupCode.TryNormalize(typed, out var code)).IsFalse();
        await Assert.That(code).IsNull();
    }

    [Test]
    public async Task Hash_IsBoundToTheSignup()
    {
        var code = SignupCode.Generate();

        await Assert.That(SignupCode.Hash(Guid.NewGuid(), code)).IsNotEqualTo(SignupCode.Hash(Guid.NewGuid(), code));
    }
}
