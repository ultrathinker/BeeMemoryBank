// One source, compiled twice: into AppPaths and (BMB_STORAGE_COPY) into Storage, which has no reference to AppPaths.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#if BMB_STORAGE_COPY
namespace BeeMemoryBank.Storage.DatabaseFiles;   // not imported by anybody who imports AppPaths: the two copies never clash
#else
namespace BeeMemoryBank.AppPaths;
#endif

/// <summary>What the first bytes of a database file say. Three answers, so that "could not be read" is never taken for "encrypted" or "plain".</summary>
public enum DatabaseHeaderState
{
    /// <summary>A plain SQLite file.</summary>
    Sqlite,
    /// <summary>A file without the SQLite magic (an encrypted database, a short or foreign file), or no file.</summary>
    NotSqlite,
    /// <summary>The file is there and cannot be read now, after the bounded wait.</summary>
    Unavailable,
}

/// <param name="State">Which of the three answers this is.</param>
/// <param name="ApplicationId">Bytes 68-71 of a plain SQLite file; 0 otherwise.</param>
/// <param name="Reason">For <see cref="DatabaseHeaderState.Unavailable"/>: why, in words that are safe to show. Null otherwise.</param>
public readonly record struct DatabaseHeader(DatabaseHeaderState State, int ApplicationId = 0, string? Reason = null);

/// <summary>A database file that is busy or cannot be read, after the bounded wait. It never means "not a database".</summary>
public sealed class DatabaseUnavailableException(string file, string reason)
    : IOException($"The database file {file} is busy or unavailable ({reason}).")
{
    public string Reason { get; } = reason;
}

/// <summary>
/// Every look at a database file (or its shared-memory file) past SQLite goes through here.
///
/// <para>On Linux and macOS closing ANY descriptor of a file drops every POSIX lock the process holds on it, SQLite's included
/// (https://www.sqlite.org/howtocorrupt.html, 2.2): another process then takes itself for the last one, moves and removes the write-ahead
/// log, and what this process writes next is lost or damages the database. And .NET takes an advisory lock on every file it opens, which
/// macOS sees as SQLite's own, so that a busy database refuses to be opened and looks unlike a database. So the live files are opened with
/// the C library's <c>open</c> (no lock) and the descriptor is kept for as long as the file has a name.</para>
///
/// <para>Windows locks belong to a handle: there the file is opened the ordinary way.</para>
/// </summary>
#if BMB_STORAGE_COPY
internal
#else
public
#endif
static class DatabaseFileReader
{
    /// <summary>The databases a node or a command line keeps connections to, and their shared-memory files: SQLite locks these two kinds.</summary>
    private static readonly HashSet<string> LiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "beememorybank.db", "beememorybank.db-shm", "chat.db", "chat.db-shm", "beememorybank.boot.db", "beememorybank.boot.db-shm",
    };

    /// <summary>The waits between the attempts to read a busy file: about two and a half seconds in all.</summary>
    private static readonly int[] WaitsMs = [20, 50, 100, 200, 400, 800, 1000];

    private static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    /// <summary>For the tests: makes the open of a path fail as it does for a file another program holds.</summary>
    internal static readonly AsyncLocal<Func<string, Exception?>?> TestOnly_OpenFault = new();

    /// <summary>For the tests: how many descriptors are currently kept.</summary>
    internal static int TestOnly_KeptCount { get { lock (KeptFiles) return KeptFiles.Count; } }

    /// <summary>For the tests: how many non-live-named hard-link descriptors are currently kept.</summary>
    internal static int TestOnly_KeptHardLinkCount { get { lock (KeptFiles) return KeptFiles.Count(k => !k.IsLiveName); } }

    /// <summary>For the tests: whether the inode currently at <paramref name="path"/> has a kept descriptor.</summary>
    internal static bool TestOnly_IsKept(string path)
    {
        if (FileIdentity.TryGet(path) is not { } now) return false;
        lock (KeptFiles) return KeptFiles.Exists(k => k.Identity.IsSameFileAs(now));
    }

    /// <summary>
    /// A read-only stream over <paramref name="path"/> that shares everything. Disposing it gives no lock of this process away. A file with a
    /// second name is treated like a live database: the other name may be one.
    /// </summary>
    public static FileStream OpenRead(string path, FileOptions options = FileOptions.None)
    {
        if (TestOnly_OpenFault.Value?.Invoke(path) is { } fault) throw fault;
        if (!OperatingSystem.IsWindows() && TryOpenKept(path) is { } kept) return kept;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, options);
    }

    /// <summary>
    /// <c>File.Copy</c> (overwriting) for a file that may be a live database: the same content, permissions and modification time, and no
    /// lock given away.
    /// </summary>
    public static void Copy(string source, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Copy(source, target, overwrite: true);
            return;
        }
        var mode = File.GetUnixFileMode(source);
        using (var from = OpenRead(source, FileOptions.SequentialScan))
        using (var to = new FileStream(target, new FileStreamOptions
               {
                   Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = mode,
               }))
            from.CopyTo(to);
        File.SetUnixFileMode(target, mode);
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    /// <summary>
    /// The header of a database file. A busy file is waited for, for a short and bounded time, and then answered
    /// <see cref="DatabaseHeaderState.Unavailable"/>; a missing one is <see cref="DatabaseHeaderState.NotSqlite"/> at once.
    /// </summary>
    public static DatabaseHeader ReadHeader(string path)
    {
        try
        {
            return WaitWhileBusy(() =>
            {
                using var stream = OpenRead(path);
                Span<byte> header = stackalloc byte[72];
                var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                if (read < 16 || !header[..16].SequenceEqual(SqliteMagic)) return new DatabaseHeader(DatabaseHeaderState.NotSqlite);
                return new DatabaseHeader(DatabaseHeaderState.Sqlite, read >= 72 ? BinaryPrimitives.ReadInt32BigEndian(header[68..]) : 0);
            });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DatabaseHeader(DatabaseHeaderState.NotSqlite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DatabaseHeader(DatabaseHeaderState.Unavailable, Reason: Why(ex));
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/>, again after a short wait while the file refuses; the last refusal is thrown. A missing file is not waited for,
    /// nor is one refused because too many are held open: that does not end by itself.
    /// </summary>
    public static T WaitWhileBusy<T>(Func<T> read)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < WaitsMs.Length
                                       && ex is not (FileNotFoundException or DirectoryNotFoundException or HeldFilesLimitException))
            {
                Thread.Sleep(WaitsMs[attempt]);
            }
        }
    }

    /// <summary>What to say about a refused read: never the exception's own text, which may carry a path.</summary>
    private static string Why(Exception ex) => ex switch
    {
        HeldFilesLimitException => $"too many hard-linked files are already held open (limit {MaxKeptHardLinks})",
        UnauthorizedAccessException => "access to it is denied",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "another program is using it",
        _ => "it cannot be read: " + ex.GetType().Name,
    };

    // ---- Linux and macOS: descriptors that are not closed -----------------------------------------------------------------------

    private sealed class Kept(SafeFileHandle handle, FileIdentityInfo identity, bool isLiveName)
    {
        public readonly SafeFileHandle Handle = handle;
        public readonly FileIdentityInfo Identity = identity;
        public readonly bool IsLiveName = isLiveName;
        public int Readers;
    }

    /// <summary>Opening one more file of a second name would pass the number of descriptors this process keeps.</summary>
    private sealed class HeldFilesLimitException(string message) : IOException(message);

    private const int MaxKeptHardLinks = 64;
    private static readonly List<Kept> KeptFiles = [];

    /// <summary>Closes kept descriptors of files that no longer have any directory entry.</summary>
    public static void ReleaseUnlinked()
    {
        if (OperatingSystem.IsWindows()) return;
        lock (KeptFiles) ForgetRemoved();
    }

    /// <summary>A stream over a kept descriptor: its own position, and nothing is closed when it is disposed.</summary>
    private sealed class BorrowedStream(Kept kept)
        : FileStream(new SafeFileHandle(kept.Handle.DangerousGetHandle(), ownsHandle: false), FileAccess.Read)
    {
        private int _returned;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (Interlocked.Exchange(ref _returned, 1) == 0) Interlocked.Decrement(ref kept.Readers);
        }
    }

    /// <summary>Null: an ordinary open will do (not a live file, no such file, or a platform that cannot say which file a name is).</summary>
    private static FileStream? TryOpenKept(string path)
    {
        if (FileIdentity.TryGet(path) is not { } now) return null;
        if (Directory.Exists(path)) return null;
        var isLiveName = LiveNames.Contains(Path.GetFileName(path));
        // An empty file is no database anybody has open (a held lock file with a second name stays refused, as before).
        if (!isLiveName && (now.LinkCount < 2 || new FileInfo(path).Length == 0)) return null;
#if !BMB_STORAGE_COPY
        // A copy taken before an update is named like a live database and is none: nobody keeps a connection to it, so there is no lock to
        // protect, and a kept descriptor would hold a copy that was removed on the disk.
        if (now.LinkCount < 2 && PreUpdateCopyLayout.IsInACopy(path) && !LinkEntry.IsLink(path)) return null;
#endif
        lock (KeptFiles)
        {
            ForgetRemoved();
            var kept = KeptFiles.Find(k => k.Identity.IsSameFileAs(now));
            if (kept is null)
            {
                if (!isLiveName && KeptHardLinkCount() >= MaxKeptHardLinks)
                    throw new HeldFilesLimitException(
                        $"Too many hard-linked files are already held open (limit {MaxKeptHardLinks}). Refusing to open {Path.GetFileName(path)} without risking SQLite locks.");
                var handle = OpenWithoutLock(path);
                kept = new Kept(handle, FileIdentity.TryGet(handle) ?? now, isLiveName);
                KeptFiles.Add(kept);
            }
            Interlocked.Increment(ref kept.Readers);
            return new BorrowedStream(kept);
        }
    }

    /// <summary>Counts kept descriptors for non-live-named hard links. Named files are never evicted because closing any descriptor drops SQLite locks on Unix.</summary>
    private static int KeptHardLinkCount()
    {
        var count = 0;
        for (var i = 0; i < KeptFiles.Count; i++)
            if (!KeptFiles[i].IsLiveName) count++;
        return count;
    }

    /// <summary>A file with no name left cannot be opened by anybody again, so its locks protect nothing: its descriptor goes.</summary>
    private static void ForgetRemoved()
    {
        for (var i = KeptFiles.Count - 1; i >= 0; i--)
        {
            var kept = KeptFiles[i];
            if (Volatile.Read(ref kept.Readers) > 0 || FileIdentity.TryGet(kept.Handle) is not { LinkCount: 0 }) continue;
            kept.Handle.Dispose();
            KeptFiles.RemoveAt(i);
        }
    }

    private const int ReadOnly = 0;
    private const int Interrupted = 4; // EINTR

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    // The iPhone: the C library by its full path (see FileIdentity).
    [DllImport("/usr/lib/libc.dylib", EntryPoint = "open", SetLastError = true)]
    private static extern int AppleOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    private static SafeFileHandle OpenWithoutLock(string path)
    {
        var apple = OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst();
        var flags = ReadOnly | (apple || OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000); // O_CLOEXEC
        while (true)
        {
            var descriptor = apple ? AppleOpen(path, flags) : Open(path, flags);
            if (descriptor >= 0) return new SafeFileHandle(descriptor, ownsHandle: true);
            var error = Marshal.GetLastPInvokeError();
            if (error == Interrupted) continue;
            throw error switch
            {
                2 => new FileNotFoundException("The file is not there.", Path.GetFileName(path)),   // ENOENT
                20 => new DirectoryNotFoundException("A part of the path is not a folder."),           // ENOTDIR
                1 or 13 => new UnauthorizedAccessException("Access to the file is denied."),           // EPERM, EACCES
                _ => new IOException($"The file could not be opened (error {error})."),
            };
        }
    }
}
