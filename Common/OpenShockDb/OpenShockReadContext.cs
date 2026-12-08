using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenShock.Common.Options;

namespace OpenShock.Common.OpenShockDb;

/// <summary>
/// Read-only context on <see cref="DatabaseOptions.ReadConn"/>, which may be served by an async replica. Only use it
/// for reads that tolerate a few hundred milliseconds of lag. Anything that authenticates, authorizes, decides a
/// write or reads back its own write belongs on <see cref="OpenShockContext"/>.
/// </summary>
/// <remarks>
/// Writes are refused twice: <see cref="SaveChanges(bool)"/> throws, and every transaction on its connections is
/// read-only on the server (<see cref="BuildConnectionString"/>), which also covers raw SQL. The latter matters
/// because the read pooler forwards to any instance, the primary included.
/// </remarks>
public sealed class OpenShockReadContext : OpenShockContext
{
    private const string ReadOnlyOption = "-c default_transaction_read_only=on";

    public OpenShockReadContext(DbContextOptions<OpenShockReadContext> options)
        : base(options)
    {
    }

    /// <summary>
    /// The read connection string with <c>default_transaction_read_only</c> set in the startup <c>options</c>.
    /// </summary>
    /// <remarks>
    /// Session state does not survive transaction pooling, so this cannot be a <c>SET</c> after connecting.
    /// PgBouncer instead tracks <c>default_transaction_read_only</c> per client (by default since 1.26, through
    /// <c>track_extra_parameters</c> since 1.20) and sets it on whichever server connection the client gets.
    /// A PgBouncer that does not track it refuses the startup parameter, so this fails closed.
    /// The pool also gets its own application name, so its metrics and its sessions in pg_stat_activity are not
    /// mixed with the read-write ones.
    /// </remarks>
    public static string BuildConnectionString(DatabaseOptions options)
    {
        var builder = new NpgsqlConnectionStringBuilder(options.EffectiveReadConn);

        var writeApplicationName = new NpgsqlConnectionStringBuilder(options.Conn).ApplicationName;
        if (string.IsNullOrEmpty(builder.ApplicationName) || builder.ApplicationName == writeApplicationName)
            builder.ApplicationName = string.IsNullOrEmpty(writeApplicationName) ? "read" : $"{writeApplicationName}-read";

        // read-write only accepts a host whose default_transaction_read_only is off, which is what gets turned on
        // below, so no host would ever qualify. primary is the same host selection without that condition.
        if (builder.TargetSessionAttributes == "read-write")
            builder.TargetSessionAttributes = "primary";

        builder.Options = string.IsNullOrWhiteSpace(builder.Options)
            ? ReadOnlyOption
            : $"{builder.Options} {ReadOnlyOption}";

        return builder.ConnectionString;
    }

    public static void ConfigureReadOptionsBuilder(DbContextOptionsBuilder optionsBuilder, DatabaseOptions options)
    {
        ConfigureOptionsBuilder(optionsBuilder, BuildConnectionString(options), options.Debug);
        optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) => throw ReadOnly();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
        throw ReadOnly();

    private static InvalidOperationException ReadOnly() =>
        new($"{nameof(OpenShockReadContext)} is read-only, write through {nameof(OpenShockContext)} instead.");
}
