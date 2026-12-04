using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenShock.Common;
using OpenShock.Common.Options;
using Testcontainers.PostgreSql;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class TimescaleDbRequirementTests
{
    private const string Community = "timescale/timescaledb:latest-pg18";
    private const string Requirement = "The database requires the TimescaleDB Community edition";

    private static PostgreSqlContainer CreateContainer(string image) => new PostgreSqlBuilder(image: image).Build();

    private static string WithDatabase(PostgreSqlContainer container, string database) =>
        new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = database }.ConnectionString;

    private static async Task Psql(PostgreSqlContainer container, string database, string sql)
    {
        var result = await container.ExecAsync(["psql", "-U", PostgreSqlBuilder.DefaultUsername, "-d", database, "-c", sql]);
        if (result.ExitCode != 0) throw new InvalidOperationException(result.Stderr);
    }

    private static async Task<bool> HasExtension(PostgreSqlContainer container, string database)
    {
        await using var connection = new NpgsqlConnection(WithDatabase(container, database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_extension WHERE extname = 'timescaledb'", connection);
        return (long)(await command.ExecuteScalarAsync())! == 1;
    }

    private static async Task<bool> HasMigrationHistory(PostgreSqlContainer container)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT to_regclass('"__EFMigrationsHistory"') IS NOT NULL""", connection);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ApplyMigrations(string connectionString)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await new ApplicationBuilder(services).ApplyPendingOpenShockMigrations(new DatabaseOptions { Conn = connectionString });
    }

    [Test]
    [Arguments("postgres:18", null)]
    [Arguments("timescale/timescaledb:latest-pg18-oss", "Found the apache edition")]
    public async Task WrongEdition_RefusesToMigrate(string image, string? reason)
    {
        await using var container = CreateContainer(image);
        await container.StartAsync();

        var exception = await Assert.That(() => ApplyMigrations(container.GetConnectionString()))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).StartsWith(Requirement);
        if (reason is not null) await Assert.That(exception.Message).Contains(reason);
        await Assert.That(await HasMigrationHistory(container)).IsFalse();
    }

    [Test]
    public async Task NotPreloaded_RefusesToMigrate()
    {
        await using var container = CreateContainer(Community);
        await container.StartAsync();
        await Psql(container, PostgreSqlBuilder.DefaultDatabase, "CREATE DATABASE fresh TEMPLATE template0");
        await Psql(container, PostgreSqlBuilder.DefaultDatabase, "CREATE DATABASE has_extension TEMPLATE template0");
        await Psql(container, "has_extension", "CREATE EXTENSION timescaledb");

        // While still preloaded the check passes, and it creates the extension only to read its license
        await OpenShockMiddlewareHelper.EnsureTimescaleDbAsync(WithDatabase(container, "fresh"));
        await Assert.That(await HasExtension(container, "fresh")).IsFalse();

        await Psql(container, PostgreSqlBuilder.DefaultDatabase, "ALTER SYSTEM SET shared_preload_libraries = 'pg_stat_statements'");
        await container.StopAsync();
        await container.StartAsync();

        // Without the extension, creating it fails; with it, it reports no license
        foreach (var (database, reason) in new[] { ("fresh", "must be preloaded"), ("has_extension", "It is not preloaded.") })
        {
            var exception = await Assert.That(() => ApplyMigrations(WithDatabase(container, database)))
                .Throws<InvalidOperationException>();

            await Assert.That(exception!.Message).StartsWith(Requirement);
            await Assert.That(exception.Message).Contains(reason);
        }
    }
}
