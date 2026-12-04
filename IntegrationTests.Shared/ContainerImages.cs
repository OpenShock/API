namespace OpenShock.IntegrationTests.Shared;

/// <summary>
/// Images the integration tests run against, kept in one place so they move together with the compose stacks.
/// </summary>
public static class ContainerImages
{
    /// <summary>postgres:18 with TimescaleDB Community, the same image the compose stacks run.</summary>
    public const string TimescaleDb = "ghcr.io/openshock/postgres-timescaledb:2.32.1-18.7-trixie";

    /// <summary>
    /// The image preloads TimescaleDB through its default command, which Testcontainers replaces with its own flags,
    /// so every container started from <see cref="TimescaleDb"/> has to pass these again.
    /// </summary>
    public static readonly string[] TimescaleDbCommand =
        ["-c", "shared_preload_libraries=timescaledb", "-c", "timescaledb.telemetry_level=off"];

    /// <summary>Same store as the compose stacks, which do not pin a version either.</summary>
    public const string Dragonfly = "ghcr.io/dragonflydb/dragonfly:latest";
}
