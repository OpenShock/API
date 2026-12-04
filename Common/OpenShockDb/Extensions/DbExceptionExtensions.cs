using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OpenShock.Common.OpenShockDb;

public static class DbExceptionExtensions
{
    /// <summary>Whether saving failed because a row with the same unique value already exists.</summary>
    public static bool IsUniqueViolation(this DbUpdateException exception)
        => exception.InnerException is PostgresException postgresException && postgresException.IsUniqueViolation();

    /// <summary>
    /// The same for a statement that ran outside SaveChanges, like a bulk update, which is not wrapped in
    /// a <see cref="DbUpdateException"/>.
    /// </summary>
    public static bool IsUniqueViolation(this PostgresException exception)
        => exception.SqlState == PostgresErrorCodes.UniqueViolation;
}
