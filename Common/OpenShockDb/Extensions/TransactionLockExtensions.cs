using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace OpenShock.Common.OpenShockDb;

public static class TransactionLockExtensions
{
    /// <summary>
    /// Tries to lock an arbitrary name for the rest of the current transaction, without waiting. Use it to
    /// serialize work that has no row of its own to lock, such as a count followed by an insert.
    /// </summary>
    /// <remarks>
    /// The lock is a Postgres advisory lock: it locks nothing but the name, and only against others that
    /// ask for the same name. It is released when the transaction commits or rolls back, and asking again
    /// inside the same transaction succeeds. The name is hashed to the 64 bit key such a lock takes, so two
    /// names can in theory collide; that costs a refusal that was not needed, never a missed lock.
    /// <para>
    /// Names are told apart the way the database tells usernames and addresses apart (the <c>ndcoll</c>
    /// collation: case and the different ways of writing one accented letter do not matter), because the
    /// hash of a text under such a collation is the hash of what it compares as. So two spellings the
    /// database would treat as one value ask for the same lock, without the caller having to fold them.
    /// </para>
    /// </remarks>
    /// <param name="database"></param>
    /// <param name="name">What to lock. Prefix it with its purpose so unrelated uses cannot meet.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>False when another transaction holds the lock.</returns>
    /// <exception cref="InvalidOperationException">There is no transaction for the lock to live in.</exception>
    public static async Task<bool> TryLockForTransactionAsync(this DatabaseFacade database, string name, CancellationToken cancellationToken = default)
    {
        if (database.CurrentTransaction is null)
            throw new InvalidOperationException("A transaction lock can only be taken inside a transaction");

        // SqlQuery reads a scalar from a column named Value.
        return await database
            .SqlQuery<bool>($"""SELECT pg_try_advisory_xact_lock(hashtextextended({name} COLLATE "ndcoll", 0)) AS "Value" """)
            .SingleAsync(cancellationToken);
    }

    /// <summary>
    /// Loads the row with primary key <paramref name="id"/> and locks it until the current transaction
    /// ends, waiting for whoever holds it. Use it to make a check and the write that depends on it one
    /// step per row: everyone else who locks the row waits, and then sees what was written.
    /// </summary>
    /// <remarks>
    /// The entity is tracked, and read after the lock was granted, so it is the row as it now stands.
    /// For an entity with a single-column primary key.
    /// </remarks>
    /// <returns>Null when there is no such row.</returns>
    /// <exception cref="InvalidOperationException">There is no transaction for the lock to live in.</exception>
    public static async Task<TEntity?> FindForUpdateAsync<TEntity, TKey>(this DbSet<TEntity> set, TKey id, CancellationToken cancellationToken = default)
        where TEntity : class
        where TKey : notnull
    {
        if (set.GetService<ICurrentDbContext>().Context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A row can only be locked inside a transaction");

        // Table and column come from the model, never from a caller, and are quoted the way the provider does.
        var sql = set.GetService<ISqlGenerationHelper>();
        var table = sql.DelimitIdentifier(set.EntityType.GetTableName()!, set.EntityType.GetSchema());
        var keyColumn = sql.DelimitIdentifier(set.EntityType.FindPrimaryKey()!.Properties.Single().GetColumnName());

        // Not composed any further: the lock clause has to stay on the outermost query.
#pragma warning disable EF1002 // Only model identifiers are put in the text; the id is a parameter.
        var rows = await set
            .FromSqlRaw($"SELECT * FROM {table} WHERE {keyColumn} = {{0}} FOR UPDATE", id)
            .ToListAsync(cancellationToken);
#pragma warning restore EF1002

        return rows.FirstOrDefault();
    }
}
