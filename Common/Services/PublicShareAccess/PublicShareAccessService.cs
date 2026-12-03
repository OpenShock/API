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

    /// <summary>Whether too many incorrect passwords were entered for this share recently.</summary>
    Task<bool> IsLockedOutAsync(Guid publicShareId);

    /// <summary>Counts an incorrect password towards the share's lockout.</summary>
    Task RecordFailedAttemptAsync(Guid publicShareId);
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

    public async Task<bool> IsLockedOutAsync(Guid publicShareId)
    {
        var value = await _redis.StringGetAsync(FailedAttemptsKey(publicShareId));
        return value.TryParse(out long count) && count >= MaxFailedAttempts;
    }

    public async Task RecordFailedAttemptAsync(Guid publicShareId)
    {
        var key = FailedAttemptsKey(publicShareId);
        var count = await _redis.StringIncrementAsync(key);
        if (count == 1) await _redis.KeyExpireAsync(key, FailedAttemptWindow);
    }

    private static RedisKey TokenKey(string token) => $"public-share-unlock:{HashingUtils.HashToken(token)}";
    private static string TokenValue(Guid publicShareId, Guid passwordStamp) => $"{publicShareId}:{passwordStamp}";
    private static RedisKey FailedAttemptsKey(Guid publicShareId) => $"public-share-unlock-failures:{publicShareId}";
}
