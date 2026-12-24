using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>The connections of a <see cref="ReceiveBatch"/>: handed out, taken back, closed.</summary>
public partial class DbConnectionFactory
{
    /// <summary>For applying many events another node sent, until disposed: see <see cref="ReceiveBatch"/>.</summary>
    public ReceiveBatch BeginReceiveBatch() => new(this);

    private BatchConnection Lend(ReceiveBatch batch)
    {
        if (IsKeyed) ThrowIfClosed();
        BatchConnection? kept;
        lock (_lifetimes)
        {
            while (_quiesced) Monitor.Wait(_lifetimes); // the same wait a new connection has
            if (batch.Idle.TryPop(out kept))
            {
                kept.Idle = false;
                kept.Counted = true;
                _open++;
            }
        }
        if (kept is not null && IsStale(kept))
        {
            kept.CloseForGood();
            kept = null;
        }
        var connection = kept ?? (BatchConnection)OpenNew(batch);
        try
        {
            connection.SetDeferred(batch.TakeDeferred());
        }
        catch
        {
            connection.CloseForGood();
            throw;
        }
        return connection;
    }

    /// <summary>Takes a disposed connection of a batch back, still open; false when it has to be closed instead.</summary>
    internal bool TryKeep(BatchConnection connection)
    {
        if (!connection.IsClean) return false;
        lock (_lifetimes)
        {
            if (_quiesced || connection.Batch.Ended || IsStale(connection)) return false;
            connection.Idle = true;
            connection.Batch.Idle.Push(connection);
            if (connection.Counted)
            {
                connection.Counted = false;
                ExitOpen();
            }
        }
        return true;
    }

    // Goes by how the connection was opened, not by what the file is now: a keyed one is good for its generation only (none
    // is, once the node is plain), a plain one only while the file is plain.
    private bool IsStale(BatchConnection connection)
    {
        if (connection.KeyedGeneration is not { } generation) return IsKeyed;
        var keys = _keys!;
        lock (_keyLock) return !(keys.IsOpen && keys.OpenGeneration == generation && generation != _closedGeneration);
    }

    internal void ReleaseIdle(ReceiveBatch batch)
    {
        BatchConnection[] idle;
        lock (_lifetimes)
        {
            idle = [.. batch.Idle];
            batch.Idle.Clear();
        }
        foreach (var connection in idle) connection.CloseForGood();
    }

    /// <summary>One commit that waits for the disk: in WAL it takes everything committed before it there with it.</summary>
    internal void CommitToDisk()
    {
        using var connection = (SqliteConnection)CreateConnection();
        long before;
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA synchronous";
            before = Convert.ToInt64(read.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        // The handle may have come with less than FULL (the blind phone sets NORMAL on one).
        if (before < 2) Execute(connection, "PRAGMA synchronous=FULL");
        try
        {
            using var write = connection.CreateCommand();
            write.CommandText =
                @"INSERT INTO tbl_migration_marker (key, value, set_at) VALUES ('received_on_disk', @value, @now)
                  ON CONFLICT(key) DO UPDATE SET value = excluded.value, set_at = excluded.set_at";
            write.Parameters.AddWithValue("@value", Guid.NewGuid().ToString("N"));
            write.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            write.ExecuteNonQuery();
        }
        finally
        {
            if (before < 2) Execute(connection, "PRAGMA synchronous=" + before.ToString(CultureInfo.InvariantCulture));
        }

        static void Execute(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }
}
