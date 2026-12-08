namespace OpenShock.Common.Options;

public sealed class DatabaseOptions
{
    /// <summary>
    /// Read-write connection, to the primary. Everything that is not explicitly a read goes here.
    /// </summary>
    public required string Conn { get; init; }

    /// <summary>
    /// Connection for <see cref="OpenShockDb.OpenShockReadContext"/>. It may land on a replica that lags the
    /// primary, so only reads that tolerate that use it. Falls back to <see cref="Conn"/> when unset.
    /// </summary>
    public string? ReadConn { get; init; }

    /// <summary>
    /// Session-level connection straight to the primary, for migrations and the TimescaleDB check. They must not
    /// go through a transaction-mode pooler. Falls back to <see cref="Conn"/> when unset.
    /// </summary>
    public string? MigrationConn { get; init; }

    public bool SkipMigration { get; init; } = false;
    public bool Debug { get; init; } = false;

    public string EffectiveReadConn => string.IsNullOrEmpty(ReadConn) ? Conn : ReadConn;

    public string EffectiveMigrationConn => string.IsNullOrEmpty(MigrationConn) ? Conn : MigrationConn;
}
