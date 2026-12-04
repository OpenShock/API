using OpenShock.API.IntegrationTests;
using OpenShock.IntegrationTests.Shared;
using TUnit.Core.Interfaces;

// The containers are started (and images pulled) by the session hook below, not by the first test, so this
// only has to cover a test's own work, including the first boot of a shared host.
[assembly: Timeout(120_000)]

// Limit parallel test execution to avoid thread pool starvation on CI runners.
// BCrypt password hashing in login/signup endpoints is synchronous and CPU-bound;
// too many concurrent tests exhaust the thread pool, causing request timeouts.
[assembly: ParallelLimiter<CiSafeParallelLimit>]

namespace OpenShock.API.IntegrationTests;

public sealed record CiSafeParallelLimit : IParallelLimit
{
    public int Limit => Math.Max(Environment.ProcessorCount * 2, 8);
}

public static class TestSessionSetup
{
    // Running tests block on the shared host's boot, which connects to Redis synchronously and needs a free thread
    [Before(TestSession)]
    public static void RaiseMinThreads()
    {
        ThreadPool.GetMinThreads(out var workerThreads, out var completionPortThreads);
        ThreadPool.SetMinThreads(Math.Max(workerThreads, new CiSafeParallelLimit().Limit * 2), completionPortThreads);
    }

    // Cold image pulls and the first migration run can take minutes on CI
    [Before(TestSession)]
    [Timeout(15 * 60_000)]
    public static Task WarmUpContainers(CancellationToken cancellationToken) =>
        Task.WhenAll(PostgresFixture.WarmUpAsync(), RedisFixture.WarmUpAsync()).WaitAsync(cancellationToken);
}
