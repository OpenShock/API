namespace OpenShock.IntegrationTests.Shared;

/// <summary>
/// Images the integration tests run against, kept in one place so they move together with the compose stacks.
/// </summary>
public static class ContainerImages
{
    /// <summary>postgres:18 with TimescaleDB Community, the same image the compose stacks run.</summary>
    public const string TimescaleDb = "ghcr.io/openshock/postgres-timescaledb:2.32.1-18.7-trixie";

    /// <summary>Same store as the compose stacks, which do not pin a version either.</summary>
    public const string Dragonfly = "ghcr.io/dragonflydb/dragonfly:latest";
}
