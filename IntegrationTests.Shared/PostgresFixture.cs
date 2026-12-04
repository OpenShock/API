using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenShock.Common;
using OpenShock.Common.Options;
using OpenShock.Internal.Common.Utils;
using Testcontainers.PostgreSql;
using TUnit.Core.Interfaces;

namespace OpenShock.IntegrationTests.Shared;

/// <summary>
/// The one Postgres database of a test session. It is brought up the way the API brings up a database on boot,
/// through <see cref="OpenShockMiddlewareHelper.ApplyPendingOpenShockMigrations"/>: the database does not exist
/// yet, so it is created, checked for TimescaleDB and migrated. That happens once, here, rather than in every host,
/// because every factory boots its own host against this database and EF's migrator is not safe to run
/// concurrently. The hosts set OPENSHOCK__DB__SKIPMIGRATION.
/// </summary>
/// <remarks>
/// The container is static so a <c>[Before(TestSession)]</c> hook can start it through <see cref="WarmUpAsync"/>
/// ahead of the first test, instead of the first test's timeout paying for an image pull.
/// </remarks>
public sealed class PostgresFixture : IAsyncInitializer, IAsyncDisposable
{
    private static readonly PostgreSqlContainer SharedContainer = new PostgreSqlBuilder(image: ContainerImages.TimescaleDb)
        .WithUsername("openshock")
        .WithPassword(CryptoUtils.RandomString(32))
        .Build();

    private static readonly Lazy<Task> Started = new(StartAsync);

    /// <summary>Connection string of the migrated database, which the container does not create by itself.</summary>
    public string ConnectionString => DatabaseConnectionString;

    private static string DatabaseConnectionString =>
        new NpgsqlConnectionStringBuilder(SharedContainer.GetConnectionString()) { Database = "openshock" }.ConnectionString;

    public PostgreSqlContainer Container => SharedContainer;

    /// <summary>Starts and migrates the database once; later calls wait for the same start.</summary>
    public static Task WarmUpAsync() => Started.Value;

    private static async Task StartAsync()
    {
        await SharedContainer.StartAsync();

        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await new ApplicationBuilder(services).ApplyPendingOpenShockMigrations(new DatabaseOptions { Conn = DatabaseConnectionString });
    }

    public Task InitializeAsync() => WarmUpAsync();

    public ValueTask DisposeAsync() => SharedContainer.DisposeAsync();
}
