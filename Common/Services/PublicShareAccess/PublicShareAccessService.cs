using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Utils;
using StackExchange.Redis;

namespace OpenShock.Common.Services.PublicShareAccess;

/// <summary>
/// Unlock tokens for password-protected public shares. A visitor who entered the password gets a token,
/// which they send along when they load the share and when they connect to its hub. A token is tied to the
/// share's password stamp, so setting or changing the password invalidates every token issued before.
/// </summary>
public interface IPublicShareAccessService
{
    /// <summary>Issues a token for a visitor who entered the correct password.</summary>
    Task<string> IssueTokenAsync(Guid publicShareId, Guid passwordStamp);

    /// <summary>Whether the token unlocks this share at its current password stamp.</summary>
    Task<bool> IsTokenValidAsync(Guid publicShareId, Guid passwordStamp, string? token);

    /// <summary>
    /// Counts a password attempt towards the share's lockout, before the password is checked, so parallel
    /// guesses cannot get past the limit.
    /// </summary>
    /// <returns>False when too many incorrect passwords were entered for this share recently.</returns>
    Task<bool> TryReserveAttemptAsync(Guid publicShareId);

    /// <summary>Gives a reserved attempt back once the password turned out correct: only incorrect ones count.</summary>
    Task ReleaseAttemptAsync(Guid publicShareId);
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

    private const int TokenLength = 32;

    private readonly IDatabase _redis;

    public PublicShareAccessService(IConnectionMultiplexer connectionMultiplexer)
    {
        _redis = connectionMultiplexer.GetDatabase();
    }

    public async Task<string> IssueTokenAsync(Guid publicShareId, Guid passwordStamp)
    {
        var token = CryptoUtils.RandomString(TokenLength);
        await _redis.StringSetAsync(TokenKey(token), TokenValue(publicShareId, passwordStamp), TokenLifetime);
        return token;
    }

    public async Task<bool> IsTokenValidAsync(Guid publicShareId, Guid passwordStamp, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != TokenLength) return false;

        var value = await _redis.StringGetAsync(TokenKey(token));
        return value.HasValue && (string?)value == TokenValue(publicShareId, passwordStamp);
    }

    public async Task<bool> TryReserveAttemptAsync(Guid publicShareId)
    {
        var count = (long)await _redis.ScriptEvaluateAsync(ReserveAttemptScript,
            [FailedAttemptsKey(publicShareId)], [(long)FailedAttemptWindow.TotalMilliseconds]);
        return count <= MaxFailedAttempts;
    }

    public Task ReleaseAttemptAsync(Guid publicShareId)
        => _redis.ScriptEvaluateAsync(ReleaseAttemptScript, [FailedAttemptsKey(publicShareId)]);

    // The window starts with the first attempt and is not extended by later ones. Increment and expiry happen
    // together, so a counter can never be left without an expiry.
    private const string ReserveAttemptScript = """
        local count = redis.call('INCR', KEYS[1])
        if count == 1 then redis.call('PEXPIRE', KEYS[1], ARGV[1]) end
        return count
        """;

    // Only decrements a counter that still exists, so one that expired in between is not recreated without an expiry.
    private const string ReleaseAttemptScript = """
        if redis.call('EXISTS', KEYS[1]) == 1 then return redis.call('DECR', KEYS[1]) end
        return 0
        """;

    private static RedisKey TokenKey(string token) => $"public-share-unlock:{HashingUtils.HashToken(token)}";
    private static string TokenValue(Guid publicShareId, Guid passwordStamp) => $"{publicShareId}:{passwordStamp}";
    private static RedisKey FailedAttemptsKey(Guid publicShareId) => $"public-share-unlock-failures:{publicShareId}";
}
