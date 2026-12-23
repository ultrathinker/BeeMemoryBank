using System.Reflection;
using System.Text.Json;
using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Storage.Boot;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Vault.Upgrade;

/// <summary>
/// The last copy before an update that could not be made: which update, and why (<see cref="PreUpdateCopy.NoSpace"/> or
/// <see cref="PreUpdateCopy.CopyFailed"/>). <paramref name="Dismissed"/>: the warning was read and is not shown again.
/// </summary>
public sealed record PreUpdateCopyFailure(string Version, int FromSchema, int ToSchema, string Reason, DateTime AtUtc, bool Dismissed = false);

/// <summary>
/// The newest copy taken before an update: the folder it lies in, when it was taken, and the schema and version it holds and was taken for.
/// <paramref name="FromVersion"/> is empty when the database did not say which version had run on it.
/// </summary>
public sealed record PreUpdateCopyInfo(string Path, DateTime TakenAtUtc, int FromSchema, int ToSchema, string FromVersion, string ToVersion);

/// <summary>
/// The copy of the database a full node takes before a newer version migrates it (migrations only go forward, so it is the way back). Called
/// by the host right before <see cref="MigrationRunner.RunMigrationsAsync"/>, with the database open. It copies only when the ledger of an
/// existing database lacks a migration of this program; a new database is not copied.
///
/// <para>The copy is <c>VACUUM INTO</c> on an open connection, so it is whole whatever is in the write-ahead log, and on an encrypted node it
/// is encrypted under the same key; the boot store, without which the encrypted database does not open, is copied beside it. It lives in
/// <see cref="PreUpdateCopyLayout.Folder"/> of the data folder, owner-only, and the last two are kept.</para>
///
/// <para>It never stops the update: with no room on the disk, or when the copy fails, nothing half-written is left, the reason is logged and
/// kept for the Admin page (<see cref="ReadFailure"/>).</para>
/// </summary>
public sealed class PreUpdateCopy(ILogger<PreUpdateCopy>? logger = null)
{
    public const string NoSpace = "no_space";
    public const string CopyFailed = "copy_failed";

    private const int CopiesKept = 2;
    private const string LockFileName = ".lock";

    /// <summary>Inside a copy: the versions it was taken between.</summary>
    private const string NoteFileName = "copy.json";

    private sealed record CopyNote(string FromVersion, string ToVersion);

    /// <summary>In <c>tbl_migration_marker</c>, written after a copy: the schema it was taken for. A database put back from a copy does not have it, so the next update copies again.</summary>
    private const string MarkerKey = "pre_update_copy_target";

    /// <summary>What must stay free for the update itself beside the copy, when the database is smaller than this.</summary>
    private const long SmallestReserve = 64L * 1024 * 1024;

    private static readonly TimeSpan LongestWaitForAnother = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The free bytes of the disk a folder is on, null when the system will not say. Settable, so that a test can have a full disk.</summary>
    public Func<string, long?> FreeBytes { get; set; } = FreeBytesOn;

    internal Action? TestOnly_AfterDatabaseCopied { get; set; }

    internal Action? TestOnly_AfterCopyMade { get; set; }

    private static string Version =>
        typeof(PreUpdateCopy).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    /// <summary>The folder of the copy being written now, null when none is.</summary>
    private volatile string? _writing;

    /// <summary>
    /// The bytes written so far of the copy being made now; 0 when none is. A start that takes long says by it that it still moves. The
    /// files are asked for their length only: a database being written is not opened.
    /// </summary>
    public long BytesBeingCopied()
    {
        if (_writing is not { } folder) return 0;
        try { return Directory.GetFiles(folder).Sum(file => new FileInfo(file).Length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    public async Task RunAsync(DbConnectionFactory factory, MigrationRunner migrator, CancellationToken ct = default)
    {
        var dataPath = Path.GetDirectoryName(Path.GetFullPath(factory.FilePath))!;
        var root = Path.Combine(dataPath, PreUpdateCopyLayout.Folder);
        PendingUpgrade? upgrade = null;
        var copied = false;
        try
        {
            upgrade = await migrator.FindPendingUpgradeAsync();
            if (upgrade is null && !Directory.Exists(root)) return;

            var lockFile = Path.Combine(root, LockFileName);
            if (PreUpdateCopyLayout.IsLink(root) || PreUpdateCopyLayout.IsLink(lockFile))
                throw new IOException("A link stands where the copies belong.");

            Directory.CreateDirectory(root);
            OwnerOnlyFile.TightenFolder(root);
            // The command line and a node may start on one folder at the same time: one of them copies, the other waits and finds it done.
            await using var held = await HoldAsync(lockFile, ct);
            RemoveUnfinished(root);
            if (upgrade is null || await IsAlreadyCopiedAsync(factory, root, upgrade.ToSchema)) return;

            var size = SizeOf(factory.FilePath) + (factory.IsSealed ? SizeOf(Path.Combine(dataPath, VaultStoreFiles.Boot)) : 0);
            if (FreeBytes(dataPath) is { } free && free < size + Math.Max(size, SmallestReserve))
            {
                logger?.LogWarning("No copy of the database is made before this update: it needs {Needed} MB and {Free} MB are free. The update goes on without it.",
                    (size + Math.Max(size, SmallestReserve)) / (1024 * 1024), free / (1024 * 1024));
                RecordFailure(dataPath, upgrade, NoSpace);
                return;
            }

            var copy = await WriteCopyAsync(factory, dataPath, root, upgrade);
            copied = true;
            TestOnly_AfterCopyMade?.Invoke();
            logger?.LogInformation("The database was copied to {Path} before the update.", copy);
            await MarkAsync(factory, upgrade.ToSchema);
            // The one just made stays whatever the clock says about the others.
            foreach (var old in Copies(root).Where(c => c != copy).Skip(CopiesKept - 1))
                if (!RemoveWithoutFollowing(old))
                    logger?.LogWarning("An older copy of the database, {Path}, could not be removed.", old);
            ForgetFailure(dataPath);
        }
        catch (MigrationRefusedException)
        {
            // The runner refuses this database and says why; there is nothing to copy before an update that does not happen.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failure = ex is SqliteException sqlite ? $"SQLite error {sqlite.SqliteErrorCode}" : ex.GetType().Name;
            // Only a copy that was due and is not there is a missing copy.
            if (upgrade is null || copied)
                logger?.LogWarning("The copies of the database taken before updates could not be looked after ({Failure}).", failure);
            else
            {
                logger?.LogWarning("The copy of the database before this update could not be made ({Failure}); the update goes on without it.", failure);
                RecordFailure(dataPath, upgrade, CopyFailed);
            }
        }
    }

    /// <summary>Why the last copy before an update was not made; null when the last one was, or none was due.</summary>
    public static PreUpdateCopyFailure? ReadFailure(string dataPath)
    {
        try
        {
            var path = Path.Combine(dataPath, PreUpdateCopyLayout.FailureFile);
            return !PreUpdateCopyLayout.IsLink(path) && File.Exists(path) ? JsonSerializer.Deserialize<PreUpdateCopyFailure>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The newest copy on this node; null when there is none.</summary>
    public static PreUpdateCopyInfo? ReadLast(string dataPath)
    {
        try
        {
            var root = Path.Combine(dataPath, PreUpdateCopyLayout.Folder);
            if (PreUpdateCopyLayout.IsLink(root) || !Directory.Exists(root)) return null;
            var copy = Copies(root).FirstOrDefault(c => File.Exists(Path.Combine(c, VaultStoreFiles.Database)));
            if (copy is null || !PreUpdateCopyLayout.TryReadName(Path.GetFileName(copy), out var taken, out var from, out var to)) return null;

            var path = Path.Combine(copy, NoteFileName);
            var note = !PreUpdateCopyLayout.IsLink(path) && File.Exists(path) ? JsonSerializer.Deserialize<CopyNote>(File.ReadAllText(path), Json) : null;
            return new PreUpdateCopyInfo(copy, taken, from, to, note?.FromVersion ?? "", note?.ToVersion ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps the record of a copy that was not made and marks its warning as read. False when the record could not be written.</summary>
    public static bool DismissFailure(string dataPath)
    {
        if (ReadFailure(dataPath) is not { } failure) return true;
        try
        {
            File.WriteAllText(Path.Combine(dataPath, PreUpdateCopyLayout.FailureFile), JsonSerializer.Serialize(failure with { Dismissed = true }, Json));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The bytes the databases of the finished copies take; 0 when there are none or they cannot be asked.</summary>
    internal static long SizeOfCopies(string dataPath)
    {
        try
        {
            var root = Path.Combine(dataPath, PreUpdateCopyLayout.Folder);
            if (PreUpdateCopyLayout.IsLink(root) || !Directory.Exists(root)) return 0;
            return Copies(root)
                .SelectMany(copy => new[] { Path.Combine(copy, VaultStoreFiles.Database), Path.Combine(copy, VaultStoreFiles.Boot) })
                .Where(file => !PreUpdateCopyLayout.IsLink(file) && File.Exists(file))
                .Sum(file => new FileInfo(file).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Removes every copy, and what is known about them: the reset of a node erases the vault, and a copy holds all of it.</summary>
    public static bool RemoveAll(string dataPath)
    {
        var removed = RemoveWithoutFollowing(Path.Combine(dataPath, PreUpdateCopyLayout.Folder));
        try { removed &= ForgetFailure(dataPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { removed = false; }
        return removed;
    }

    /// <summary>False when a link stands where the note belongs: it is left there.</summary>
    private static bool ForgetFailure(string dataPath)
    {
        var path = Path.Combine(dataPath, PreUpdateCopyLayout.FailureFile);
        if (PreUpdateCopyLayout.IsLink(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Removes a folder of copies with what is really in it. A link, the folder itself or anything inside, is left where it is and nothing
    /// behind it is looked at. True when nothing is left.
    /// </summary>
    private static bool RemoveWithoutFollowing(string folder)
    {
        if (PreUpdateCopyLayout.IsLink(folder)) return false;
        if (!Directory.Exists(folder)) return !File.Exists(folder) || SnapshotStaging.TryCleanupFile(folder);
        var whole = true;
        try
        {
            foreach (var entry in Directory.GetFileSystemEntries(folder))
            {
                if (PreUpdateCopyLayout.IsLink(entry)) whole = false;
                else if (Directory.Exists(entry)) whole &= RemoveWithoutFollowing(entry);
                else whole &= SnapshotStaging.TryCleanupFile(entry);
            }
            if (whole) Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return whole;
    }

    private async Task<string> WriteCopyAsync(DbConnectionFactory factory, string dataPath, string root, PendingUpgrade upgrade)
    {
        var partial = Path.Combine(root, PreUpdateCopyLayout.PartialPrefix + Guid.NewGuid().ToString("N"));
        OwnerOnlyFile.CreateDirectory(partial);
        _writing = partial;
        try
        {
            // An empty file of the right permissions first: VACUUM INTO accepts it and keeps them.
            var database = Path.Combine(partial, VaultStoreFiles.Database);
            OwnerOnlyFile.CreateNew(database).Dispose();
            string before;
            using (var source = factory.CreateConnection())
            {
                before = await VersionThatRanAsync(source);
                await source.ExecuteAsync("VACUUM INTO @database", new { database }, commandTimeout: 0);
            }

            // A copy made this way may number rows anew, which the full-text indexes join on.
            using (var copied = factory.OpenFile(database))
                await Fts5IndexVerifier.VerifyAndRebuildAsync(copied);
            TestOnly_AfterDatabaseCopied?.Invoke();

            if (factory.IsSealed)
            {
                var boot = Path.Combine(partial, VaultStoreFiles.Boot);
                OwnerOnlyFile.CreateNew(boot).Dispose();
                using var source = new BootStoreConnectionFactory(Path.Combine(dataPath, VaultStoreFiles.Boot)).OpenReadOnly();
                await source.ExecuteAsync("VACUUM INTO @boot", new { boot }, commandTimeout: 0);
            }

            using (var note = OwnerOnlyFile.CreateNew(Path.Combine(partial, NoteFileName)))
                await JsonSerializer.SerializeAsync(note, new CopyNote(before, Version), Json);

            var final = Path.Combine(root, PreUpdateCopyLayout.NameOf(DateTime.UtcNow, upgrade.FromSchema, upgrade.ToSchema));
            Directory.Move(partial, final);
            return final;
        }
        catch
        {
            RemoveWithoutFollowing(partial);
            throw;
        }
        finally
        {
            _writing = null;
        }
    }

    // The version this node last said it runs (its own node state, written since 2.12); empty when the database does not say.
    private static async Task<string> VersionThatRanAsync(System.Data.IDbConnection connection)
    {
        var tables = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('tbl_node_state', 'tbl_node_identity')");
        return tables == 2
            ? await connection.ExecuteScalarAsync<string?>(
                "SELECT s.app_version FROM tbl_node_state s JOIN tbl_node_identity i ON s.node_id = i.node_id COLLATE NOCASE LIMIT 1") ?? ""
            : "";
    }

    /// <summary>The finished copies, the newest first (their names begin with the time).</summary>
    private static IEnumerable<string> Copies(string root) =>
        Directory.GetDirectories(root).Where(d => PreUpdateCopyLayout.IsCopyName(Path.GetFileName(d)) && !PreUpdateCopyLayout.IsLink(d))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal);

    /// <summary>What an interrupted copy left, and a copy whose database is gone (the encryption of an open node erases its plain copies).</summary>
    private static void RemoveUnfinished(string root)
    {
        foreach (var folder in Directory.GetDirectories(root))
        {
            var name = Path.GetFileName(folder);
            if (PreUpdateCopyLayout.IsLink(folder)) continue;
            if (name.StartsWith(PreUpdateCopyLayout.PartialPrefix, StringComparison.Ordinal)
                || (PreUpdateCopyLayout.IsCopyName(name) && !File.Exists(Path.Combine(folder, VaultStoreFiles.Database))))
                RemoveWithoutFollowing(folder);
        }
    }

    // A migration that fails leaves the ledger part of the way: the next start must not take that half-migrated database for a copy and push
    // the good one out.
    private static async Task<bool> IsAlreadyCopiedAsync(DbConnectionFactory factory, string root, int toSchema)
    {
        using var connection = factory.CreateConnection();
        return await HasMarkersAsync(connection)
            && await connection.ExecuteScalarAsync<string?>("SELECT value FROM tbl_migration_marker WHERE key = @MarkerKey", new { MarkerKey }) == toSchema.ToString()
            && Copies(root).Any(c => c.EndsWith($"-to-{toSchema:000}", StringComparison.Ordinal));
    }

    private static async Task MarkAsync(DbConnectionFactory factory, int toSchema)
    {
        using var connection = factory.CreateConnection();
        if (await HasMarkersAsync(connection))
            await connection.ExecuteAsync(
                @"INSERT INTO tbl_migration_marker (key, value, set_at) VALUES (@MarkerKey, @value, @now)
                  ON CONFLICT(key) DO UPDATE SET value = excluded.value, set_at = excluded.set_at",
                new { MarkerKey, value = toSchema.ToString(), now = DateTime.UtcNow.ToString("o") });
    }

    private static async Task<bool> HasMarkersAsync(System.Data.IDbConnection connection) =>
        await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'tbl_migration_marker'") > 0;

    private static async Task<FileStream> HoldAsync(string path, CancellationToken ct)
    {
        var until = DateTime.UtcNow + LongestWaitForAnother;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(path) && DateTime.UtcNow < until)
            {
                await Task.Delay(500, ct);
            }
        }
    }

    private void RecordFailure(string dataPath, PendingUpgrade? upgrade, string reason)
    {
        try
        {
            var path = Path.Combine(dataPath, PreUpdateCopyLayout.FailureFile);
            if (PreUpdateCopyLayout.IsLink(path))
            {
                logger?.LogWarning("The note that no copy was made is not written: {Path} is a link.", path);
                return;
            }
            var failure = new PreUpdateCopyFailure(Version, upgrade?.FromSchema ?? 0, upgrade?.ToSchema ?? 0, reason, DateTime.UtcNow);
            File.WriteAllText(path, JsonSerializer.Serialize(failure, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("The note that no copy was made could not be written ({Failure}).", ex.GetType().Name);
        }
    }

    private static long SizeOf(string database) =>
        new[] { database, database + "-wal" }.Where(File.Exists).Sum(f => new FileInfo(f).Length);

    private static long? FreeBytesOn(string folder)
    {
        try
        {
            // Unix takes any folder and answers for the file system it is on (a mounted volume included); Windows takes a drive.
            var full = Path.GetFullPath(folder);
            return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(full)! : full).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
