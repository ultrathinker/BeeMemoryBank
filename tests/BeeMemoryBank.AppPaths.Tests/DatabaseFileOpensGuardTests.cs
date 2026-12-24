using System.Text.RegularExpressions;

namespace BeeMemoryBank.AppPaths.Tests;

/// <summary>
/// Guard: a source file that handles database files opens a file past SQLite only at the places listed here, each with its reason. A plain
/// open and close of a database (or its shared-memory file) that this process has a connection to drops SQLite's locks on Linux and macOS, and
/// another process's writes are then lost (see <see cref="DatabaseFileReader"/>). Read a database file with
/// <see cref="DatabaseFileReader.OpenRead"/>, <see cref="DatabaseFileReader.ReadHeader"/> or <see cref="DatabaseFileReader.Copy"/>.
/// </summary>
public class DatabaseFileOpensGuardTests
{
    /// <summary>What makes a source file one that handles database files.</summary>
    private static readonly Regex HandlesDatabases = new(
        @"beememorybank\.db|chat\.db|boot\.db|VaultStoreFiles\.(Database|Chat|Boot)|VaultStoreProbe\.(Database|Chat|Boot)|DatabaseFileName|DbConnectionFactory|\bdb[Pp]ath\b|\b[Dd]atabasePath\b|VaultFiles\.|VaultCopier",
        RegexOptions.Compiled);

    private static readonly Regex DirectOpen = new(
        @"new\s+FileStream\s*\(|File\.Open(Read|Write|Handle|Text)?\s*\(|File\.Copy\s*\(|File\.Replace\s*\(|File\.ReadAll(Bytes|Lines|Text)(Async)?\s*\(|new\s+FileInfo\([^)]*\)\s*\.\s*(Open(Read|Write|Text)?|CopyTo)\s*\(|(?<!DatabaseFileReader)(?<!container)\.\s*Open(Read|Write|Text)\s*\(|new\s+StreamReader\s*\(\s*(?!new\s+MemoryStream)",
        RegexOptions.Compiled);

    private const string Reader = "the lock-neutral reader itself";
    private const string LockFile = "a lock file or a marker of its own, never a database";
    private const string Package = "packages, archives, manifests, media blobs or other files of its own, never a live database";
    private const string Staged = "a staged, extracted or newly built copy that no other process has open";
    private const string NoConnections = "runs in a process that has no connection to the database";
    private const string Secrets = "a key or certificate file";

    /// <summary>Per file: how many direct opens, and why none of them can drop the locks of a live database.</summary>
    private static readonly Dictionary<string, (int Count, string Why)> Allowed = new(StringComparer.Ordinal)
    {
        ["libs/BeeMemoryBank.AppPaths/DatabaseFileReader.cs"] = (3, Reader),
        ["libs/BeeMemoryBank.AppPaths/LegacyDataRescue.cs"] = (4, NoConnections + " (the rescue runs before the node starts)"),
        ["libs/BeeMemoryBank.AppPaths/SealIntent.cs"] = (5, LockFile + " (and its JSON journal)"),
        ["libs/BeeMemoryBank.AppPaths/VaultFiles.cs"] = (1, LockFile),
        ["libs/BeeMemoryBank.Blind.AppCore/Services/Blind/Accounts/BlindLegacyAdoption.cs"] = (1, NoConnections + " (the app's start)"),
        ["libs/BeeMemoryBank.Blind.PhoneClient/Sync/Blind/BlindPhoneReplicaClient.cs"] = (14, Package + "; a phone is one process"),
        ["libs/BeeMemoryBank.Core/Services/MediaBlobBackfillService.cs"] = (1, Package),
        ["libs/BeeMemoryBank.Infrastructure/AutoUnlock/ServerAutoUnlockService.cs"] = (1, Secrets + " (JSON record file)"),
        ["libs/BeeMemoryBank.Infrastructure/OsAutoUnlock/OsAutoUnlockService.cs"] = (1, Secrets),
        ["libs/BeeMemoryBank.Profiles/VaultCopier.cs"] = (1, NoConnections + " (the desktop app stops the node before moving a profile)"),
        ["libs/BeeMemoryBank.Rekey/RekeyD1Check.cs"] = (1, Staged + " (the new vault, its connections closed)"),
        ["libs/BeeMemoryBank.Rekey/Steps/RekeyPreflight.cs"] = (2, "runs while re-key holds the vault's exclusive connection; reads media files and copies in the temp folder"),
        ["libs/BeeMemoryBank.Storage/Sqlite/MigrationRunner.cs"] = (2, "reads embedded SQL resources with StreamReader, never a database file"),
        ["libs/BeeMemoryBank.Sync/Blind/BaselineStore.cs"] = (5, Package),
        ["libs/BeeMemoryBank.Sync/Blind/Format2/BlindPackageV2Writer.cs"] = (2, Package),
        ["libs/BeeMemoryBank.Vault/Core/Services/MediaService.cs"] = (1, Package),
        ["libs/BeeMemoryBank.Vault/Sealed/SealMigrationService.cs"] = (1, Staged + " (the flush of the encrypted targets)"),
        ["libs/BeeMemoryBank.Vault/Sealed/SealVerifier.cs"] = (1, Staged),
        ["libs/BeeMemoryBank.Vault/Sync/JoinSnapshotCipher.cs"] = (3, Staged),
        ["libs/BeeMemoryBank.Vault/Sync/SnapshotJoinClient.cs"] = (6, Package),
        ["libs/BeeMemoryBank.Vault/Upgrade/PreUpdateCopy.cs"] = (3, LockFile + " (and its two JSON notes)"),
        ["mobile/BeeMemoryBank.Phone.Shared/Services/PhoneSealing.cs"] = (1, LockFile + " (the note of an owed encryption)"),
        ["server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs"] = (1, Package),
        ["server/BeeMemoryBank.Api/Services/Blind/BaselineProducer.cs"] = (5, Staged),
        ["server/BeeMemoryBank.Api/Services/Blind/BlindNodeManager.cs"] = (2, Package),
        ["server/BeeMemoryBank.Api/Services/Blind/BlindPackageBuilder.cs"] = (1, Package),
        ["server/BeeMemoryBank.Api/Services/Blind/BlindSeedCutover.cs"] = (6, Staged),
        ["server/BeeMemoryBank.Api/Services/Blind/BlindSeedService.cs"] = (3, Package),
        ["server/BeeMemoryBank.Api/Services/Blind/BlindSeedService.Format2.cs"] = (2, Package),
        ["server/BeeMemoryBank.Api/Services/BlindPhone/AndroidBackupRestoreSource.cs"] = (2, Package),
        ["server/BeeMemoryBank.Api/Services/CompactionService.cs"] = (1, Package),
        ["server/BeeMemoryBank.Api/Services/Lan/NodeEndpointsAnnouncer.cs"] = (2, Secrets),
        ["server/BeeMemoryBank.Api/Services/Recovery/BaselineRestoreRun.cs"] = (5, Staged),
        ["server/BeeMemoryBank.Api/Services/RestoreInitiatorService.cs"] = (2, Package),
        ["server/BeeMemoryBank.Api/Services/SealedStaging.cs"] = (2, Staged),
        ["server/BeeMemoryBank.Api/Services/SessionSnapshotKeyOperations.cs"] = (1, Staged),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.Blind.cs"] = (2, Package),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.Create.cs"] = (2, Staged),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.Crypto.cs"] = (3, Staged),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.FilteredVariant.cs"] = (3, Staged),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.Maintenance.cs"] = (4, Package),
        ["server/BeeMemoryBank.Api/Services/SnapshotService.Restore.cs"] = (2, Staged),
        ["server/BeeMemoryBank.Cli/Commands/SnapshotCommand.cs"] = (1, Secrets),
        ["desktop/BeeMemoryBank.Desktop/Services/ExistingProfileTarget.cs"] = (1, NoConnections + " (the desktop app)"),
    };

    [Fact]
    public void A_file_that_handles_databases_opens_none_of_them_past_the_listed_places()
    {
        var root = RepoRoot();
        var seen = 0;
        var tooMany = new List<string>();
        foreach (var folder in new[] { "libs", "server", "desktop", "mobile" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Contains("/bin/") || relative.Contains("/obj/")) continue;
                var code = string.Join('\n', File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
                if (!HandlesDatabases.IsMatch(code)) continue;
                var opens = DirectOpen.Matches(code).Count;
                if (opens == 0) continue;
                seen++;
                var allowed = Allowed.TryGetValue(relative, out var entry) ? entry.Count : 0;
                if (opens > allowed) tooMany.Add($"{relative}: {opens} direct opens, {allowed} listed");
            }

        seen.Should().BeGreaterThan(20, "the scan sees the sources");
        tooMany.Should().BeEmpty(
            "read a database file through DatabaseFileReader; a place that can never open a live one is listed here with its reason");
    }

    [Theory]
    [InlineData("using var s = new FileInfo(dbPath).OpenRead();")]
    [InlineData("using var s = new FileInfo(dbPath).Open(FileMode.Open);")]
    [InlineData("using var s = file.OpenWrite();")]
    [InlineData("var text = File.ReadAllText(dbPath);")]
    [InlineData("using var r = new StreamReader(dbPath);")]
    public void DirectOpen_sees_FileInfo_Open_ReadAllText_and_StreamReader(string snippet)
    {
        DirectOpen.IsMatch(snippet).Should().BeTrue();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("Could not locate the repository root from " + AppContext.BaseDirectory);
    }
}
