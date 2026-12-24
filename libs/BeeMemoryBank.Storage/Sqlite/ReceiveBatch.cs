using BeeMemoryBank.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// For applying what another node sends, many events in a row. In the flow that began it, a connection of the factory that is
/// done with is kept and handed out again (<see cref="BatchConnection"/>), and a statement it has run before is not prepared again.
/// Transactions, locks and what a statement sees are those of an ordinary connection of the factory.
///
/// <para>Inside <see cref="Defer"/> a commit does not wait for the disk (WAL with synchronous=NORMAL): a process that dies
/// loses nothing, a power cut may lose the newest commits, never an older one while a newer one stays. <see cref="Persist"/>
/// makes one full commit, after which everything committed before it is on disk. Call it before anything says that what was
/// received is here: a cursor, an answer, a row deleted in another file.</para>
/// </summary>
public sealed class ReceiveBatch : IDisposable
{
    private static readonly AsyncLocal<ReceiveBatch?> Ambient = new();
    private static readonly AsyncLocal<bool> Deferred = new();
    private static readonly HashSet<ReceiveBatch> Live = [];

    private readonly DbConnectionFactory _factory;
    private readonly ReceiveBatch? _outer;
    private volatile bool _unpersisted;
    private volatile bool _ended;

    /// <summary>The connections kept for the next one that asks; guarded by the factory.</summary>
    internal readonly Stack<BatchConnection> Idle = new();

    internal bool Ended => _ended;

    /// <summary>Whether the batch this flow is in has deferred commits that nothing has put on disk yet.</summary>
    internal static bool AnythingUnpersisted => Ambient.Value is { _unpersisted: true, _ended: false };

    internal ReceiveBatch(DbConnectionFactory factory)
    {
        _factory = factory;
        _outer = Ambient.Value;
        lock (Live) Live.Add(this);
        // Set here, in a synchronous method, so it stays set in the caller's flow.
        Ambient.Value = this;
    }

    /// <summary>The batch of <paramref name="factory"/> that this flow is in, or null.</summary>
    internal static ReceiveBatch? Of(DbConnectionFactory factory)
    {
        for (var batch = Ambient.Value; batch != null; batch = batch._outer)
            if (!batch._ended && batch._factory == factory) return batch;
        return null;
    }

    /// <summary>Until disposed, what this flow commits on a connection of a batch may reach the disk with a later full commit.
    /// Without a batch it changes nothing.</summary>
    public static IDisposable Defer()
    {
        var previous = Deferred.Value;
        Deferred.Value = true;
        return new Restore(previous);
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Deferred.Value = previous;
    }

    /// <summary>Whether a connection handed out now defers its commits; if it does, <see cref="Persist"/> has something to do.</summary>
    internal bool TakeDeferred()
    {
        // Nothing would ever put on disk what is deferred under a batch that has ended.
        if (_ended || !Deferred.Value) return false;
        _unpersisted = true;
        return true;
    }

    /// <summary>Everything committed before this call is on disk when it returns.</summary>
    public void Persist()
    {
        if (!_unpersisted) return;
        var deferred = Deferred.Value;
        Deferred.Value = false;
        try
        {
            // Cleared before the commit: what another flow defers from here on is for the next call.
            _unpersisted = false;
            _factory.CommitToDisk();
        }
        catch
        {
            _unpersisted = true;
            throw;
        }
        finally
        {
            Deferred.Value = deferred;
        }
    }

    /// <summary>Closes the kept connections of every batch: for whoever is about to delete or replace database files without the
    /// factory's own barrier (<see cref="DbConnectionFactory.BeginQuiesce"/> and the end of a sealed generation do it themselves).</summary>
    public static void ReleaseIdle() => ReleaseIdle(null);

    internal static void ReleaseIdle(DbConnectionFactory? only)
    {
        ReceiveBatch[] live;
        lock (Live) live = [.. Live.Where(batch => only is null || batch._factory == only)];
        foreach (var batch in live) batch._factory.ReleaseIdle(batch);
    }

    public void Dispose()
    {
        if (_ended) return;
        try
        {
            Persist();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or VaultSealedException)
        {
            // The last resort only: whoever has to know that it is on disk calls Persist and lets it fail.
        }
        _ended = true; // first: a connection handed back from here on is closed, not kept
        _factory.ReleaseIdle(this);
        lock (Live) Live.Remove(this);
        Ambient.Value = _outer;
    }
}
