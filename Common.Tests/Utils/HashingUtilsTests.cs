using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class HashingUtilsTests
{
    // --- HashSha256 ---

    [Test]
    [Arguments("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [Arguments("test", "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]
    [Arguments("Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. Ut enim ad minim veniam, quis nostrud exercitation ullamco laboris nisi ut aliquip ex ea commodo consequat. Duis aute irure dolor in", "2fac5f5f1d048a84fbb75c389f4596e05023ac17da4fcf45a5954d2d9a394301")]
    public async Task HashSha256(string str, string expectedHash)
    {
        var result = HashingUtils.HashSha256(str);
        await Assert.That(result).IsEqualTo(expectedHash);
    }

    // --- HashPassword / VerifyPassword ---

    [Test]
    public async Task HashPassword_VerifyPassword_Roundtrip()
    {
        var password = "MySecureP@ssw0rd!";
        var hash = HashingUtils.HashPassword(password);

        var result = HashingUtils.VerifyPassword(password, hash);
        await Assert.That(result.Verified).IsTrue();
        await Assert.That(result.NeedsRehash).IsFalse();
    }

    [Test]
    public async Task HashPassword_StartsWithBcryptPrefix()
    {
        var hash = HashingUtils.HashPassword("test");
        await Assert.That(hash.StartsWith("bcrypt:")).IsTrue();
    }

    [Test]
    public async Task VerifyPassword_WrongPassword_ReturnsFalse()
    {
        var hash = HashingUtils.HashPassword("correct");
        var result = HashingUtils.VerifyPassword("wrong", hash);
        await Assert.That(result.Verified).IsFalse();
    }

    [Test]
    public async Task VerifyPassword_InvalidHashFormat_ReturnsFalse()
    {
        var result = HashingUtils.VerifyPassword("test", "notahash");
        await Assert.That(result.Verified).IsFalse();
    }

    // Accounts from before bcrypt still carry a PBKDF2 hash: it must verify, and ask to be rehashed.
    // PBKDF2-SHA512, 1000 iterations, salt 00..0F, password "LegacyP@ssw0rd".
    private const string LegacyPbkdf2Hash = "pbkdf2:$1$1000$AAECAwQFBgcICQoLDA0ODwbD1jMBBv8AhWB2BeiziTfpSS8lIWAMl5FTqGJX64O9";

    [Test]
    public async Task VerifyPassword_LegacyPbkdf2_VerifiesAndNeedsRehash()
    {
        var result = HashingUtils.VerifyPassword("LegacyP@ssw0rd", LegacyPbkdf2Hash);
        await Assert.That(result.Verified).IsTrue();
        await Assert.That(result.NeedsRehash).IsTrue();
    }

    [Test]
    public async Task VerifyPassword_LegacyPbkdf2_WrongPassword_ReturnsFalse()
    {
        var result = HashingUtils.VerifyPassword("WrongP@ssw0rd", LegacyPbkdf2Hash);
        await Assert.That(result.Verified).IsFalse();
    }

    // --- GetPasswordHashingAlgorithm ---

    [Test]
    [Arguments("bcrypt:$2a$11$...", PasswordHashingAlgorithm.BCrypt)]
    [Arguments("pbkdf2:somehash", PasswordHashingAlgorithm.PBKDF2)]
    [Arguments("argon2:hash", PasswordHashingAlgorithm.Unknown)]
    [Arguments("nocolonhere", PasswordHashingAlgorithm.Unknown)]
    [Arguments(":hash", PasswordHashingAlgorithm.Unknown)]   // empty prefix
    public async Task GetPasswordHashingAlgorithm(string combinedHash, PasswordHashingAlgorithm expected)
    {
        await Assert.That(HashingUtils.GetPasswordHashingAlgorithm(combinedHash)).IsEqualTo(expected);
    }

    // --- HashToken / VerifyToken ---

    [Test]
    public async Task HashToken_ReturnsSha256OfToken()
    {
        var token = "my-api-token";
        var hash = HashingUtils.HashToken(token);
        var expected = HashingUtils.HashSha256(token);
        await Assert.That(hash).IsEqualTo(expected);
    }

    [Test]
    public async Task VerifyToken_CorrectToken_Verified()
    {
        var token = "test-token-123";
        var hash = HashingUtils.HashToken(token);
        var result = HashingUtils.VerifyToken(token, hash);
        await Assert.That(result.Verified).IsTrue();
        await Assert.That(result.NeedsRehash).IsFalse();
    }

    [Test]
    public async Task VerifyToken_WrongToken_NotVerified()
    {
        var hash = HashingUtils.HashToken("correct-token");
        var result = HashingUtils.VerifyToken("wrong-token", hash);
        await Assert.That(result.Verified).IsFalse();
    }

    [Test]
    public async Task VerifyToken_EmptyToken_NotVerified()
    {
        var hash = HashingUtils.HashToken("something");
        var result = HashingUtils.VerifyToken("", hash);
        await Assert.That(result.Verified).IsFalse();
    }

    // Tokens issued before the switch to SHA-256 are stored as bcrypt hashes (they contain '$').
    [Test]
    public async Task VerifyToken_LegacyBcryptHash_VerifiesAndNeedsRehash()
    {
        var bcryptHash = HashingUtils.HashPassword("legacy-token");

        var result = HashingUtils.VerifyToken("legacy-token", bcryptHash);
        await Assert.That(result.Verified).IsTrue();
        await Assert.That(result.NeedsRehash).IsTrue();

        await Assert.That(HashingUtils.VerifyToken("other-token", bcryptHash).Verified).IsFalse();
    }

    // --- VerifyPasswordFake ---

    // The delay faked for an account that does not exist is drawn from how long real checks took. It has
    // to stay in their range: recorded in the wrong unit it once came out a hundred times longer, so a
    // sign-in with an unknown name hung for the better part of a minute.
    [Test]
    public async Task VerifyPasswordFake_TakesAboutAsLongAsARealCheck_NotAHundredTimesLonger()
    {
        var hash = HashingUtils.HashPassword("SomePassword123#");
        var realChecks = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) HashingUtils.VerifyPassword("SomePassword123#", hash);
        var fiveRealChecks = realChecks.Elapsed;

        var fake = System.Diagnostics.Stopwatch.StartNew();
        await HashingUtils.VerifyPasswordFake();

        // Five real checks together are far more than one faked one should ever take, with room for noise.
        await Assert.That(fake.Elapsed).IsLessThan(fiveRealChecks * 3 + TimeSpan.FromSeconds(1));
    }
}
