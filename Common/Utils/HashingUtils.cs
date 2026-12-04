using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BCrypt.Net;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Utils;
// LatencyEmulator and PBKDF2PasswordHasher stay in OpenShock.Internal.Common; only the password
// hashing policy itself is kept local.

namespace OpenShock.Common.Utils;

public static class HashingUtils
{
    private const string BCryptPrefix = "bcrypt";
    private const string Pbkdf2Prefix = "pbkdf2";
    private const HashType BCryptHashType = HashType.SHA512;

    private static readonly LatencyEmulator VerifyTiming = new(200, 100);
    
    public readonly record struct VerifyHashResult(bool Verified, bool NeedsRehash);
    private static readonly VerifyHashResult VerifyHashFailureResult = new(false, false);
    
    /// <summary>
    /// Hashes string using SHA-256 and returns the result as a lowercase string
    /// </summary>
    /// <param name="str"></param>
    /// <returns></returns>
    public static string HashSha256(string str)
    {
        Span<byte> hashDigest = stackalloc byte[SHA256.HashSizeInBytes];

        var nAlloc = str.Length <= 512
            ? Encoding.UTF8.GetMaxByteCount(str.Length)
            : Encoding.UTF8.GetByteCount(str);
        var buffer = nAlloc <= 256
            ? stackalloc byte[nAlloc]
            : new byte[nAlloc];

        var byteCount = Encoding.UTF8.GetBytes(str, buffer);

        SHA256.HashData(buffer[..byteCount], hashDigest);

        return Convert.ToHexStringLower(hashDigest);
    }
    
    private static PasswordHashingAlgorithm PasswordHashingAlgorithmFromPrefix(ReadOnlySpan<char> prefix)
    {
        return prefix switch
        {
            BCryptPrefix => PasswordHashingAlgorithm.BCrypt,
            Pbkdf2Prefix => PasswordHashingAlgorithm.PBKDF2,
            _ => PasswordHashingAlgorithm.Unknown,
        };
    }
    public static PasswordHashingAlgorithm GetPasswordHashingAlgorithm(ReadOnlySpan<char> combinedHash)
    {
        int index = combinedHash.IndexOf(':');
        if (index <= 0) return PasswordHashingAlgorithm.Unknown;
        
        return PasswordHashingAlgorithmFromPrefix(combinedHash[..index]);
    }

    public static string HashPassword(string password)
    {
        return $"{BCryptPrefix}:{BCrypt.Net.BCrypt.EnhancedHashPassword(password, BCryptHashType)}";
    }
    
    public static VerifyHashResult VerifyPassword(string password, string combinedHash)
    {
        int index = combinedHash.IndexOf(':');
        if (index <= 0) return VerifyHashFailureResult;
        
        var algorithm = PasswordHashingAlgorithmFromPrefix(combinedHash.AsSpan(0, index));

        if (algorithm == PasswordHashingAlgorithm.BCrypt)
        {
            var start = Stopwatch.GetTimestamp();
            var verified =  BCrypt.Net.BCrypt.EnhancedVerify(password, combinedHash[(index + 1)..], BCryptHashType);
            var stop = Stopwatch.GetTimestamp();
            // Converted, not subtracted: timestamps count in units of Stopwatch.Frequency, which on Linux is
            // a nanosecond, a hundred times finer than the ticks the emulator takes. Recorded raw, the delay
            // faked for an unknown account came out a hundred times longer than a real check.
            VerifyTiming.Record(Stopwatch.GetElapsedTime(start, stop).Ticks);
            
            return new VerifyHashResult
            {
                Verified = verified,
                NeedsRehash = false
            };
        }

        if (algorithm == PasswordHashingAlgorithm.PBKDF2)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            return new VerifyHashResult
            {
                Verified = PBKDF2PasswordHasher.Verify(password, combinedHash, customName: Pbkdf2Prefix + ":"),
                NeedsRehash = true
            };
#pragma warning restore CS0618 // Type or member is obsolete
        }
        
        return VerifyHashFailureResult;
    }

    public static Task VerifyPasswordFake()
    {
        return Task.Delay(VerifyTiming.GetFake());
    }

    public static string HashToken(string token)
    {
        // BE CAREFUL, changing this will break leaked token reporting.
        return HashSha256(token);
    }

    public static VerifyHashResult VerifyToken(string token, string hashedToken)
    {
        if (string.IsNullOrEmpty(token)) return VerifyHashFailureResult;

        if (hashedToken.Contains('$'))
        {
            return VerifyPassword(token, hashedToken) with { NeedsRehash = true };
        }
        
        return new VerifyHashResult(HashToken(token) == hashedToken, false);
    }
}
