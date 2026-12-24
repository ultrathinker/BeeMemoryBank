using System.Data;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// The one place a write transaction of the bank is opened (BEGIN IMMEDIATE). Its first statement reads the schema.
///
/// <para>Without that read SQLite can fail a statement once with "no such table": another connection has changed the schema (a VACUUM, a
/// new table or index), this connection has not used the full-text table since it loaded the schema, foreign keys are on, and the statement
/// updates a foreign key column of a row whose trigger writes the full-text table. The read reloads the schema while the write lock is held,
/// so nothing can change it again before the commit. <c>PRAGMA schema_version</c> does not do this; the read has to use a table.</para>
/// </summary>
public static class SqliteTransactions
{
    /// <summary>A harmless statement that makes the connection load the current schema.</summary>
    public const string ReadSchemaSql = "SELECT 1 FROM sqlite_master LIMIT 1";

    public static SqliteTransaction BeginWriteTransaction(this SqliteConnection connection)
    {
        var transaction = connection.BeginTransaction();
        try
        {
            ReadSchema(connection, transaction);
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
        return transaction;
    }

    public static IDbTransaction BeginWriteTransaction(this IDbConnection connection)
    {
        if (connection is SqliteConnection sqlite) return sqlite.BeginWriteTransaction();
        var transaction = connection.BeginTransaction();
        try
        {
            ReadSchema(connection, transaction);
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
        return transaction;
    }

    /// <summary>
    /// A transaction for reading only: every query in it sees the database as the first one did. Takes no write lock.
    /// </summary>
    public static IDbTransaction BeginReadSnapshot(this IDbConnection connection) =>
        connection is SqliteConnection sqlite ? sqlite.BeginTransaction(deferred: true) : connection.BeginTransaction();

    private static void ReadSchema(IDbConnection connection, IDbTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ReadSchemaSql;
        command.ExecuteScalar();
    }
}
