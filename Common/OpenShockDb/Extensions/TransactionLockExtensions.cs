using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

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
            .SqlQuery<bool>($"""SELECT pg_try_advisory_xact_lock(hashtextextended({name}, 0)) AS "Value" """)
            .SingleAsync(cancellationToken);
    }
}
