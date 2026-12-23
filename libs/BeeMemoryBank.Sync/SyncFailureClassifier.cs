using BeeMemoryBank.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Sync;

/// <summary>
/// The single place an apply failure's exception is turned into "permanent" (quarantine after a
/// handful of tries, see <see cref="SyncEventQuarantine.QuarantineThreshold"/>) or "deferred"
/// (retry for hours — <see cref="SyncEventQuarantine.DeferredQuarantineBudget"/> — before it too
/// is given up on).
///
/// <para>
/// Mirrors <see cref="ConflictResolver"/>'s shape and reason: <see cref="SyncClient"/>'s pull
/// loop and the DEK-rotation and blob-transport paths all need the same "is this worth retrying"
/// answer, and hand-copied versions of one rule drift the moment someone fixes only one of them.
/// Everything funnels through here instead: an exception opts in by implementing
/// <see cref="IDeferrableSyncFailure"/>, and anything that hasn't is Permanent — the safe default
/// for an exception type nobody has reasoned about yet.
/// </para>
///
/// <para>
/// A passing condition of this node's own storage is Deferred too, wherever it sits in the chain of causes: the database
/// is busy or locked, the disk is full or fails (SQLite's busy, locked, full and I/O error codes, and an
/// <see cref="IOException"/>). A few minutes of a full disk must not make a node give up on events for good. The other
/// SQLite codes stay Permanent: a UNIQUE or FOREIGN KEY failure or a corrupt row is the same at the next try.
/// </para>
/// </summary>
public static class SyncFailureClassifier
{
    public static SyncFailureKind Classify(Exception ex) =>
        ex is IDeferrableSyncFailure || IsPassingStorageFailure(ex) ? SyncFailureKind.Deferred : SyncFailureKind.Permanent;

    private static bool IsPassingStorageFailure(Exception ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
            if (cause is IOException || cause is SqliteException { SqliteErrorCode: SqliteBusy or SqliteLocked or SqliteIoError or SqliteFull })
                return true;
        return false;
    }

    private const int SqliteBusy = 5, SqliteLocked = 6, SqliteIoError = 10, SqliteFull = 13;
}
