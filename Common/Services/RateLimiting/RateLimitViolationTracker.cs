using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.OpenShockDb;
using StackExchange.Redis;

namespace OpenShock.Common.Services.RateLimiting;

/// <summary>
/// Counts in Redis, where a count costs one round trip and forgets itself, and writes to the database only
/// when an account passes the threshold: once per <see cref="Threshold"/> refused requests.
/// </summary>
public sealed class RateLimitViolationTracker : IRateLimitViolationTracker
{
    /// <summary>
    /// Refused requests within <see cref="Window"/> that get an account flagged. A client that runs into a
    /// limit and backs off stays far below this, one that ignores the answer and keeps going does not.
    /// </summary>
    public const int Threshold = 50;

    /// <summary>How long refused requests are counted together, from the first of them.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    /// <summary>An account's most refused endpoints that go onto its flag each time it passes the threshold.</summary>
    private const int MaxEndpointsPerFlagging = 10;

    private const int MaxEndpointLength = 256;

    private const string TotalField = "total";
    private const string EndpointFieldPrefix = "endpoint:";

    private readonly IConnectionMultiplexer _redis;
    private readonly OpenShockContext _db;

    public RateLimitViolationTracker(IConnectionMultiplexer redis, OpenShockContext db)
    {
        _redis = redis;
        _db = db;
    }

    /// <summary>
    /// The endpoint a request went to, as its method and route template. The template and not the path,
    /// so that the ids in a path do not make every request an endpoint of its own.
    /// </summary>
    public static string DescribeEndpoint(HttpContext context)
    {
        var route = context.GetEndpoint() is RouteEndpoint endpoint ? endpoint.RoutePattern.RawText : null;
        var described = $"{context.Request.Method} {route ?? "(no route)"}";

        return described.Length > MaxEndpointLength ? described[..MaxEndpointLength] : described;
    }

    private static string CounterKey(Guid userId) => $"ratelimit-violations:{userId:N}";

    /// <inheritdoc />
    public async Task RecordAsync(Guid userId, string endpoint, CancellationToken cancellationToken = default)
    {
        var redis = _redis.GetDatabase();
        var key = CounterKey(userId);

        var total = await redis.HashIncrementAsync(key, TotalField);
        await redis.HashIncrementAsync(key, EndpointFieldPrefix + endpoint);
        // Only where there is none yet, so the window starts at the first refused request and is not
        // pushed back by every further one.
        await redis.KeyExpireAsync(key, Window, ExpireWhen.HasNoExpiry);

        if (total % Threshold != 0) return;

        var fields = await redis.HashGetAllAsync(key);
        var endpoints = fields
            .Where(field => field.Name.StartsWith(EndpointFieldPrefix))
            .OrderByDescending(field => (long)field.Value)
            .Take(MaxEndpointsPerFlagging)
            .Select(field => field.Name.ToString()[EndpointFieldPrefix.Length..])
            .ToArray();

        // One statement, as several instances may pass the threshold for the same account at once. The
        // flag an account already has grows: it is one flag until an admin dismisses it.
        var id = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await _db.Database.ExecuteSqlAsync($"""
            INSERT INTO user_rate_limit_flags (id, user_id, violation_count, endpoints, created_at, last_violation_at)
            VALUES ({id}, {userId}, {Threshold}, {endpoints}, {now}, {now})
            ON CONFLICT (user_id) DO UPDATE SET
                violation_count = user_rate_limit_flags.violation_count + EXCLUDED.violation_count,
                last_violation_at = GREATEST(user_rate_limit_flags.last_violation_at, EXCLUDED.last_violation_at),
                endpoints = ARRAY(SELECT DISTINCT e FROM unnest(user_rate_limit_flags.endpoints || EXCLUDED.endpoints) AS e ORDER BY e)
            """, cancellationToken);
    }
}
