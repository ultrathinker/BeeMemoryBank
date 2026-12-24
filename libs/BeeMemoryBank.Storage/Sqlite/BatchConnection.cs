using System.Data;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// A connection of a <see cref="ReceiveBatch"/>. It is a <see cref="SqliteConnection"/> in every respect except that disposing it
/// hands it back to the batch, still open, and that a statement run again is not prepared again. It is closed for real when the
/// batch ends, when the factory takes the database away (a switch of the file, the end of a sealed generation), or when it comes
/// back not clean: a transaction open or a reader not closed.
/// </summary>
internal sealed class BatchConnection(string connectionString, DbConnectionFactory factory, ReceiveBatch batch) : SqliteConnection(connectionString)
{
    // Statement texts that differ by the number of parameters of a list are few; more than this is not worth keeping.
    private const int KeptStatements = 128;

    // Pages of the write-ahead log before a commit moves them into the database (1000 by default). One event writes some
    // tens of pages, many of them the same ones again: moving them less often writes each fewer times. 16 MB of log.
    private const int CheckpointPages = 4000;

    private readonly Dictionary<string, KeptCommand> _kept = new(StringComparer.Ordinal);
    private readonly List<SqliteDataReader> _readers = [];
    private long? _original; // synchronous as the handle came, put back before it goes
    private long _current;
    private long? _originalCheckpoint; // as well
    private bool _closing;

    internal ReceiveBatch Batch => batch;

    /// <summary>Handed back and kept by the batch.</summary>
    internal bool Idle { get; set; }

    /// <summary>Counted among the factory's open connections.</summary>
    internal bool Counted { get; set; }

    /// <summary>The open generation of a sealed file the connection was keyed in; null when it was opened without a key.</summary>
    internal long? KeyedGeneration { get; set; }

    public override SqliteCommand CreateCommand() =>
        new BatchCommand(this) { Connection = this, CommandTimeout = DefaultTimeout, Transaction = Transaction };

    /// <summary>Whether commits wait for the disk (as the handle came) or not (NORMAL); not inside a transaction.</summary>
    internal void SetDeferred(bool deferred)
    {
        if (_original is null)
        {
            _originalCheckpoint = Read("PRAGMA wal_autocheckpoint");
            if (_originalCheckpoint is > 0 and < CheckpointPages)
                Run("PRAGMA wal_autocheckpoint=" + CheckpointPages.ToString(CultureInfo.InvariantCulture));
            _original = _current = Read("PRAGMA synchronous");
        }
        var wanted = deferred ? Math.Min(_original.Value, 1) : _original.Value;
        if (wanted != _current) SetSynchronous(wanted);
    }

    private void SetSynchronous(long value)
    {
        Run("PRAGMA synchronous=" + value.ToString(CultureInfo.InvariantCulture));
        _current = value;
    }

    private long Read(string sql)
    {
        using var command = new SqliteCommand(sql, this);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void Run(string sql)
    {
        using var command = new SqliteCommand(sql, this);
        command.ExecuteNonQuery();
    }

    /// <summary>True when nothing of the last user is left on it: no transaction, no reader that still holds a view of the database.</summary>
    internal bool IsClean
    {
        get
        {
            var clean = State == ConnectionState.Open && Transaction is null && raw.sqlite3_get_autocommit(Handle) != 0
                        && _readers.TrueForAll(reader => reader.IsClosed);
            if (clean) _readers.Clear();
            return clean;
        }
    }

    internal SqliteDataReader Track(SqliteDataReader reader)
    {
        _readers.Add(reader);
        return reader;
    }

    /// <summary>The command kept for this text, or null when it is not one to keep or is running now.</summary>
    internal KeptCommand? Kept(string text)
    {
        if (_kept.TryGetValue(text, out var kept)) return kept.Running ? null : kept;
        if (_kept.Count >= KeptStatements || !IsData(text)) return null;
        kept = new KeptCommand { Connection = this, CommandText = text };
        _kept[text] = kept;
        return kept;
    }

    // Reading and writing rows only: a PRAGMA or an ATTACH (which may hold a key) is prepared each time and forgotten.
    private static bool IsData(string text)
    {
        var start = text.AsSpan().TrimStart();
        return start.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) || start.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) || start.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("WITH", StringComparison.OrdinalIgnoreCase) || start.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    public override void Close()
    {
        if (State == ConnectionState.Open && !_closing)
        {
            _closing = true;
            try
            {
                Transaction?.Dispose();
                _readers.Clear();
                foreach (var command in _kept.Values) command.Dispose();
                _kept.Clear();
                try
                {
                    if (_original is { } original && _current != original) SetSynchronous(original);
                    if (_originalCheckpoint is > 0 and < CheckpointPages)
                        Run("PRAGMA wal_autocheckpoint=" + _originalCheckpoint.Value.ToString(CultureInfo.InvariantCulture));
                }
                catch (SqliteException)
                {
                    // A handle that keeps a changed setting must not serve anyone else. Cleared while it is still out: the pool
                    // marks every connection it has, so this one is destroyed when it is returned just below. Cleared after
                    // that, it would lie in the pool for a moment, ready for another thread to take.
                    ClearPool(this);
                }
            }
            finally
            {
                _closing = false;
            }
        }
        base.Close();
        if (Counted)
        {
            Counted = false;
            factory.ExitOpen();
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Idle: a second dispose of what was handed back already, which is nothing.
        if (disposing && (Idle || factory.TryKeep(this))) return;
        base.Dispose(disposing);
    }

    /// <summary>Closes it whatever it was doing.</summary>
    internal void CloseForGood()
    {
        Idle = false;
        Close();
        base.Dispose(true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>A command of a <see cref="BatchConnection"/>: runs on the command kept for its text where there is one.</summary>
internal sealed class BatchCommand(BatchConnection connection) : SqliteCommand
{
    public override SqliteDataReader ExecuteReader(System.Data.CommandBehavior behavior)
    {
        var kept = (behavior & System.Data.CommandBehavior.CloseConnection) == 0 ? connection.Kept(CommandText) : null;
        if (kept is null) return connection.Track(base.ExecuteReader(behavior));

        kept.Parameters.Clear();
        foreach (SqliteParameter parameter in Parameters) kept.Parameters.Add(parameter);
        kept.Transaction = Transaction;
        kept.CommandTimeout = CommandTimeout;
        return connection.Track(kept.ExecuteReader(behavior));
    }
}

/// <summary>A prepared command a <see cref="BatchConnection"/> runs again and again.</summary>
internal sealed class KeptCommand : SqliteCommand
{
    internal bool Running => DataReader is { IsClosed: false };
}
