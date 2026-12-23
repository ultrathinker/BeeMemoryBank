using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Sync.DekRotation;

/// <summary>
/// Which failures of taking over a key rotation are temporary: the rotation stays pending and is tried again. Everything else (a constraint
/// violation, a damaged database, an envelope that does not open) is permanent and recorded as failed.
/// </summary>
public static class RotationFailures
{
    // SQLite primary result codes: SQLITE_BUSY, SQLITE_LOCKED, SQLITE_IOERR, SQLITE_FULL.
    private static readonly int[] TemporarySqlite = [5, 6, 10, 13];

    public static bool IsTemporary(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            // The session or the encrypted database closed under the apply; the disk or a file could not be written.
            if (e is SessionLockedException or VaultSealedException or IOException) return true;
            if (e is SqliteException sqlite && TemporarySqlite.Contains(sqlite.SqliteErrorCode)) return true;
        }
        return false;
    }
}
