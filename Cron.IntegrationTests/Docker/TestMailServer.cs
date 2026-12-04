using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using TUnit.Core.Interfaces;

namespace OpenShock.Cron.IntegrationTests.Docker;

/// <summary>
/// Mailpit, which the Cron host delivers to over SMTP and the tests read back over its HTTP API. Static for the
/// same reason as the shared Postgres and Redis fixtures: a session hook starts it ahead of the first test.
/// </summary>
public sealed class TestMailServer : IAsyncInitializer, IAsyncDisposable
{
    private static readonly IContainer SharedContainer = new ContainerBuilder("axllent/mailpit:latest") // Same as Dev/docker-compose.yml, which does not pin it either
        .WithPortBinding(1025, true)
        .WithPortBinding(8025, true)
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/api/v1/info")))
        .Build();

    private static readonly Lazy<Task> Started = new(() => SharedContainer.StartAsync());

    public IContainer Container => SharedContainer;

    public string SmtpHost => SharedContainer.Hostname;
    public int SmtpPort => SharedContainer.GetMappedPublicPort(1025);
    public string ApiBaseUrl => $"http://{SharedContainer.Hostname}:{SharedContainer.GetMappedPublicPort(8025)}";

    public static Task WarmUpAsync() => Started.Value;

    public Task InitializeAsync() => WarmUpAsync();
    public ValueTask DisposeAsync() => SharedContainer.DisposeAsync();
}
