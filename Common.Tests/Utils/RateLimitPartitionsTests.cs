using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class RateLimitPartitionsTests
{
    private static readonly IPAddress RemoteIp = IPAddress.Parse("203.0.113.5");

    private static DefaultHttpContext CreateContext(IPAddress? ip = null, Guid? userId = null, params string[] roles)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = ip;
        if (userId is not null)
        {
            List<Claim> claims = [new(ClaimTypes.NameIdentifier, userId.Value.ToString())];
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        }
        return context;
    }

    private static ResolvedAutomationToken SetAutomationToken(HttpContext context, params AutomationTokenType[] types)
    {
        var token = new ResolvedAutomationToken(Guid.NewGuid(), "test", types, "hash");
        context.SetResolvedAutomationToken(token);
        return token;
    }

    /// <summary>How many permits the partition's limiter hands out in a row before refusing, up to <paramref name="max"/>.</summary>
    private static int CountPermits(RateLimitPartition<string> partition, int max)
    {
        using var limiter = partition.Factory(partition.PartitionKey);
        var leases = new List<RateLimitLease>();
        try
        {
            for (var i = 0; i < max; i++)
            {
                var lease = limiter.AttemptAcquire();
                leases.Add(lease);
                if (!lease.IsAcquired) return i;
            }
            return max;
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    [Test]
    public async Task TryBypass_WithoutAutomationToken_ReturnsNull()
    {
        await Assert.That(RateLimitPartitions.TryBypass(CreateContext(RemoteIp))).IsNull();
    }

    [Test]
    public async Task TryBypass_TurnstileOnlyToken_ReturnsNull()
    {
        var context = CreateContext(RemoteIp);
        SetAutomationToken(context, AutomationTokenType.Turnstile);

        await Assert.That(RateLimitPartitions.TryBypass(context)).IsNull();
    }

    [Test]
    public async Task TryBypass_RateLimitToken_IsUnlimitedPartitionOfThatToken()
    {
        var context = CreateContext(RemoteIp);
        var token = SetAutomationToken(context, AutomationTokenType.Turnstile, AutomationTokenType.RateLimit);

        var partition = RateLimitPartitions.TryBypass(context);

        await Assert.That(partition).IsNotNull();
        await Assert.That(partition!.Value.PartitionKey).IsEqualTo($"automation-token-{token.Id}");
        await Assert.That(CountPermits(partition.Value, 5000)).IsEqualTo(5000);
    }

    [Test]
    public async Task Global_RateLimitToken_BypassesTheUserLimit()
    {
        var context = CreateContext(RemoteIp, Guid.NewGuid());
        var token = SetAutomationToken(context, AutomationTokenType.RateLimit);

        await Assert.That(RateLimitPartitions.Global(context).PartitionKey).IsEqualTo($"automation-token-{token.Id}");
    }

    [Test]
    public async Task Global_AnonymousLoopback_IsUnlimited()
    {
        var partition = RateLimitPartitions.Global(CreateContext(IPAddress.Loopback));

        await Assert.That(partition.PartitionKey).IsEqualTo("ip-loopback-nolimit");
        await Assert.That(CountPermits(partition, 5000)).IsEqualTo(5000);
    }

    [Test]
    public async Task Global_AnonymousRemote_IsLimitedPerIp()
    {
        var partition = RateLimitPartitions.Global(CreateContext(RemoteIp));

        await Assert.That(partition.PartitionKey).IsEqualTo($"ip-{RemoteIp}");
        await Assert.That(CountPermits(partition, 5000)).IsEqualTo(1000);
    }

    [Test]
    public async Task Global_User_IsLimitedPerUser()
    {
        var userId = Guid.NewGuid();
        var partition = RateLimitPartitions.Global(CreateContext(RemoteIp, userId));

        await Assert.That(partition.PartitionKey).IsEqualTo($"user-{userId}");
        await Assert.That(CountPermits(partition, 5000)).IsEqualTo(120);
    }

    [Test]
    public async Task Global_Staff_IsLimitedLikeAnyUser()
    {
        var userId = Guid.NewGuid();
        var partition = RateLimitPartitions.Global(CreateContext(RemoteIp, userId, "Staff"));

        await Assert.That(partition.PartitionKey).IsEqualTo($"user-{userId}");
    }

    [Test]
    [Arguments("Admin")]
    [Arguments("System")]
    public async Task Global_Privileged_IsUnlimited(string role)
    {
        var partition = RateLimitPartitions.Global(CreateContext(RemoteIp, Guid.NewGuid(), role));

        await Assert.That(partition.PartitionKey).IsEqualTo("privileged-nolimit");
        await Assert.That(CountPermits(partition, 5000)).IsEqualTo(5000);
    }

    [Test]
    public async Task Auth_IsLimitedPerIp_EvenForPrivilegedUsers()
    {
        var partition = RateLimitPartitions.Auth(CreateContext(RemoteIp, Guid.NewGuid(), "Admin"));

        await Assert.That(partition.PartitionKey).IsEqualTo(RemoteIp.ToString());
        await Assert.That(CountPermits(partition, 100)).IsEqualTo(10);
    }

    [Test]
    public async Task Auth_RateLimitToken_Bypasses()
    {
        var context = CreateContext(RemoteIp);
        var token = SetAutomationToken(context, AutomationTokenType.RateLimit);

        await Assert.That(RateLimitPartitions.Auth(context).PartitionKey).IsEqualTo($"automation-token-{token.Id}");
    }
}
