using Testcontainers.Redis;
using TUnit.Core.Interfaces;

namespace OpenShock.IntegrationTests.Shared;

/// <summary>
/// The one Redis-compatible store of a test session. Static for the same reason as <see cref="PostgresFixture"/>.
/// </summary>
public sealed class RedisFixture : IAsyncInitializer, IAsyncDisposable
{
    private static readonly RedisContainer SharedContainer = new RedisBuilder(image: ContainerImages.Dragonfly)
        .WithCommand("--notify_keyspace_events=Ex")
        .Build();

    private static readonly Lazy<Task> Started = new(() => SharedContainer.StartAsync());

    public RedisContainer Container => SharedContainer;

    public static Task WarmUpAsync() => Started.Value;

    public Task InitializeAsync() => WarmUpAsync();

    public ValueTask DisposeAsync() => SharedContainer.DisposeAsync();
}
