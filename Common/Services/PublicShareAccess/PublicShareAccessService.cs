using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;

namespace OpenShock.Common.Services.PublicShareAccess;

/// <summary>
/// Unlock tokens for password-protected public shares. A visitor who entered the password gets a token,
/// which they send along when they load the share and when they connect to its hub. A token is a data-protected
/// payload of the share and its password stamp, so nothing is stored, and setting or changing the password
/// invalidates every token issued before.
/// </summary>
public interface IPublicShareAccessService
{
    /// <summary>Issues a token for a visitor who entered the correct password.</summary>
    string IssueToken(Guid publicShareId, Guid passwordStamp);

    /// <summary>Whether the token unlocks this share at its current password stamp.</summary>
    bool IsTokenValid(Guid publicShareId, Guid passwordStamp, string? token);

    /// <summary>
    /// Counts a password attempt towards the share's lockout, before the password is checked, so parallel
    /// guesses cannot get past the limit.
    /// </summary>
    /// <returns>
    /// The reservation, to hand to <see cref="ReleaseAttemptAsync"/>, or null when too many incorrect passwords were
    /// entered for this share recently. A rejected attempt is not counted.
    /// </returns>
    Task<string?> TryReserveAttemptAsync(Guid publicShareId);

    /// <summary>
    /// Gives a reserved attempt back once the password turned out correct: only incorrect ones count. Does nothing
    /// when the window it was reserved in has ended.
    /// </summary>
    Task ReleaseAttemptAsync(Guid publicShareId, string reservation);
}

public sealed class PublicShareAccessService : IPublicShareAccessService
{
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(12);

    /// <summary>
    /// Incorrect passwords allowed per share within <see cref="FailedAttemptWindow"/>, from any visitor.
    /// Per-IP limits alone would let a botnet guess indefinitely.
    /// </summary>
    public const int MaxFailedAttempts = 20;
    public static readonly TimeSpan FailedAttemptWindow = TimeSpan.FromMinutes(15);

    private const string ProtectorPurpose = "OpenShock.PublicShareUnlock";

    private readonly IDatabase _redis;
    private readonly ITimeLimitedDataProtector _protector;

    public PublicShareAccessService(IConnectionMultiplexer connectionMultiplexer, IDataProtectionProvider dataProtectionProvider)
    {
        _redis = connectionMultiplexer.GetDatabase();
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose).ToTimeLimitedDataProtector();
    }

    public string IssueToken(Guid publicShareId, Guid passwordStamp)
        => _protector.Protect(TokenPayload(publicShareId, passwordStamp), TokenLifetime);

    public bool IsTokenValid(Guid publicShareId, Guid passwordStamp, string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;

        try
        {
            return _protector.Unprotect(token) == TokenPayload(publicShareId, passwordStamp);
        }
        catch (CryptographicException)
        {
            // Malformed, tampered, expired, or protected with a revoked key.
            return false;
        }
    }

    public async Task<string?> TryReserveAttemptAsync(Guid publicShareId)
    {
        var result = await _redis.ScriptEvaluateAsync(ReserveAttemptScript, [FailedAttemptsKey(publicShareId)],
            [(long)FailedAttemptWindow.TotalMilliseconds, MaxFailedAttempts, Guid.NewGuid().ToString("N")]);
        return result.IsNull ? null : (string?)result;
    }

    public Task ReleaseAttemptAsync(Guid publicShareId, string reservation)
        => _redis.ScriptEvaluateAsync(ReleaseAttemptScript, [FailedAttemptsKey(publicShareId)], [reservation]);

    // The counter is a hash of the attempt count and the id of its window. The window starts with the first attempt
    // and is not extended by later ones; it gets its expiry in the same operation that creates it. The reservation
    // is the window id, so a release only counts against the window it was reserved in.
    private const string ReserveAttemptScript = """
        local count = tonumber(redis.call('HGET', KEYS[1], 'count') or '0')
        if count >= tonumber(ARGV[2]) then return false end
        if redis.call('EXISTS', KEYS[1]) == 0 then
            redis.call('HSET', KEYS[1], 'window', ARGV[3])
            redis.call('PEXPIRE', KEYS[1], ARGV[1])
        end
        redis.call('HINCRBY', KEYS[1], 'count', 1)
        return redis.call('HGET', KEYS[1], 'window')
        """;

    // A window holding no incorrect password is dropped, so the window starts with the first incorrect one.
    private const string ReleaseAttemptScript = """
        if redis.call('HGET', KEYS[1], 'window') ~= ARGV[1] then return 0 end
        if redis.call('HINCRBY', KEYS[1], 'count', -1) <= 0 then redis.call('DEL', KEYS[1]) end
        return 0
        """;

    private static string TokenPayload(Guid publicShareId, Guid passwordStamp) => $"{publicShareId:N}:{passwordStamp:N}";
    private static RedisKey FailedAttemptsKey(Guid publicShareId) => $"public-share-unlock-failures:{publicShareId}";
}
