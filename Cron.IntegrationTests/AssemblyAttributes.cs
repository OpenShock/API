using OpenShock.Cron.IntegrationTests.Docker;
using OpenShock.IntegrationTests.Shared;

// The containers are started (and images pulled) by the session hook below, not by the first test, so this
// only has to cover a test's own work, including the first boot of the Cron host.
[assembly: Timeout(120_000)]

namespace OpenShock.Cron.IntegrationTests;

public static class TestSessionSetup
{
    // Cold image pulls and the first migration run can take minutes on CI
    [Before(TestSession)]
    [Timeout(15 * 60_000)]
    public static Task WarmUpContainers(CancellationToken cancellationToken) =>
        Task.WhenAll(PostgresFixture.WarmUpAsync(), RedisFixture.WarmUpAsync(), TestMailServer.WarmUpAsync()).WaitAsync(cancellationToken);
}
