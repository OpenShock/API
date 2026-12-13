using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Utils;

/// <summary>
/// The partition selectors of the rate limiter policies registered in <see cref="OpenShockServiceHelper"/>.
/// </summary>
public static class RateLimitPartitions
{
    /// <summary>
    /// If the request resolved an automation token granting RateLimit, skip every limiter on it.
    /// Selectors are sync and the AutomationTokenMiddleware (which runs before UseRateLimiter)
    /// has already populated HttpContext.Items, so this is just a dictionary lookup.
    /// </summary>
    public static RateLimitPartition<string>? TryBypass(HttpContext ctx)
    {
        var bypass = ctx.GetResolvedAutomationToken();
        return bypass is not null && bypass.Types.Contains(AutomationTokenType.RateLimit)
            ? RateLimitPartition.GetNoLimiter($"automation-token-{bypass.Id}")
            : null;
    }

    /// <summary>
    /// Global fallback limiter: per IP for anonymous callers (loopback unlimited), per user otherwise,
    /// with admins and the system unlimited.
    /// </summary>
    public static RateLimitPartition<string> Global(HttpContext context)
    {
        if (TryBypass(context) is RateLimitPartition<string> bypassPartition) return bypassPartition;

        var user = context.User;
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            var ip = context.GetRemoteIP();
            if (IPAddress.IsLoopback(ip)) return RateLimitPartition.GetNoLimiter("ip-loopback-nolimit");

            return RateLimitPartition.GetSlidingWindowLimiter($"ip-{ip}", _ =>
                new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 1000,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 100
                });
        }

        if (user.HasClaim(claim => claim is { Type: ClaimTypes.Role, Value: "Admin" or "System" }))
            return RateLimitPartition.GetNoLimiter("privileged-nolimit");

        return RateLimitPartition.GetSlidingWindowLimiter($"user-{userId}", _ =>
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                // No queue: this limiter runs after authentication, so a queued request would
                // still execute, seconds later, with a session or API token that may have been
                // revoked while it waited. Over the limit means 429, now.
                QueueLimit = 0
            });
    }

    /// <summary>
    /// Avatar upload limiter: a handful per user at once, each of which comes back two minutes after it
    /// was used. Someone trying out pictures is slowed down a little, not locked out until a window ends.
    /// </summary>
    public static RateLimitPartition<string> AvatarUpload(HttpContext context)
    {
        if (TryBypass(context) is RateLimitPartition<string> bypassPartition) return bypassPartition;

        // The endpoint is behind authentication, so there is a user. The address is only a fallback.
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var partition = string.IsNullOrEmpty(userId) ? $"avatar-upload-ip-{context.GetRemoteIP()}" : $"avatar-upload-user-{userId}";

        return RateLimitPartition.GetTokenBucketLimiter(partition, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = 5,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromMinutes(2),
            // Over the limit means 429 now, with when the next upload is possible. Nothing waits in line.
            QueueLimit = 0
        });
    }

    /// <summary>Authentication endpoints limiter: a small fixed window per IP.</summary>
    public static RateLimitPartition<string> Auth(HttpContext context)
    {
        if (TryBypass(context) is RateLimitPartition<string> bypassPartition) return bypassPartition;

        var ip = context.GetRemoteIP().ToString();
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1)
        });
    }
}
