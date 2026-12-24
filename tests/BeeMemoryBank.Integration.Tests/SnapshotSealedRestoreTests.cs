using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using BeeMemoryBank.TestSupport;
using BeeMemoryBank.Vault.Sealed;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Restores on an encrypted node (docs/design/step-b-spec.md 8.4, 10.7, red tests 15.1.7 restore half, 15.1.9 network restore, 15.1.16 restore half):
/// the container is opened in memory and imported into a staging copy under the vault's page key, the staged database is edited and swapped like
/// today, the boot store is told before and after (hooks), a plain database in an archive is refused before anything is extracted, and a snapshot
/// of an earlier vault key is opened through its key envelope. The boot-store side is a recording double: the mirror of track 2 is not on this branch.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class SnapshotSealedRestoreTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    private const string Changed = "Changed after the snapshot";

    private sealed class RecordingHooks(Func<Task>? whileBefore = null) : ISealedRestoreHooks
    {
        public List<string> Calls { get; } = [];
        public byte[]? StagedDek { get; private set; }
        public long StagedSlots { get; private set; }

        public async Task BeforeSwapAsync(SqliteConnection staged, byte[] stagedMasterDek, CancellationToken ct)
        {
            Calls.Add("before");
            StagedDek = (byte[])stagedMasterDek.Clone();
            StagedSlots = staged.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_key_slot");
            if (whileBefore is not null) await whileBefore();
        }

        public Task AfterSwapAsync(CancellationToken ct)
        {
            Calls.Add("after");
            return Task.CompletedTask;
        }
    }

    private sealed class ReleaseOnWarningLogger(Action onWarning) : ILogger<SnapshotService>
    {
        private int _warnings;
        public int Warnings => Volatile.Read(ref _warnings);
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            var message = formatter(state, exception);
            lock (Messages) Messages.Add(message);
            if (Interlocked.Increment(ref _warnings) == 1) onWarning();
        }
    }

    private static string DisplayName(DbConnectionFactory factory)
    {
        using var c = factory.CreateConnection();
        return c.ExecuteScalar<string>("SELECT display_name FROM tbl_node_identity")!;
    }

    private static void SetDisplayName(DbConnectionFactory factory, string name)
    {
        using var c = factory.CreateConnection();
        c.Execute("UPDATE tbl_node_identity SET display_name = @name", new { name });
    }

    private static long Count(DbConnectionFactory factory, string sql)
    {
        using var c = factory.CreateConnection();
        return c.ExecuteScalar<long>(sql);
    }

    private static bool StagingIsEmpty(string dir)
    {
        var staging = SnapshotStaging.DirIn(dir);
        return !Directory.Exists(staging) || !Directory.EnumerateFileSystemEntries(staging).Any();
    }

    private static byte[] FileHash(string path) => SHA256.HashData(File.ReadAllBytes(path));

    private static byte[] ReadSharedBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>A plain node of its own (a vault that was reset and set up again): fresh identity, fresh master DEK, the same password.</summary>
    private static async Task<(string Root, string Dir, DbConnectionFactory Factory, SessionService Session, SnapshotService Snapshots)> NewPlainNodeAsync(string password)
    {
        DapperConfig.Configure();
        var root = Path.Combine(Path.GetTempPath(), "bmb-plain2-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "data");
        Directory.CreateDirectory(dir);
        var factory = new DbConnectionFactory(Path.Combine(dir, "beememorybank.db"));
        await new MigrationRunner(factory).RunMigrationsAsync();
        var nodeRepo = new NodeIdentityRepository(factory);
        var keySlots = new KeySlotRepository(factory);
        await new InitializationService(nodeRepo, keySlots, new UserRepository(factory), factory).InitializeAsync("admin", "Node2", password);
        var session = new SessionService(keySlots);
        (await session.UnlockAsync(password)).Should().BeTrue();
        var snapshots = new SnapshotService(dir, factory, nodeRepo, new NullLamportClock(), keys: new SessionSnapshotKeyOperations(session));
        return (root, dir, factory, session, snapshots);
    }

    private static void DropPlainNode(string root, DbConnectionFactory factory)
    {
        factory.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
    }

    /// <summary>The same archive with one entry's bytes changed (the entry list and the manifest are kept).</summary>
    private static void RewriteArchive(string source, string target, string entryName, Func<byte[], byte[]> change)
    {
        using var input = File.OpenRead(source);
        using var gzipIn = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new TarReader(gzipIn);
        using var output = File.Create(target);
        using var gzipOut = new GZipStream(output, CompressionLevel.Optimal);
        using var writer = new TarWriter(gzipOut, TarEntryFormat.Pax);
        while (reader.GetNextEntry() is { } entry)
        {
            using var memory = new MemoryStream();
            entry.DataStream!.CopyTo(memory);
            var bytes = entry.Name == entryName ? change(memory.ToArray()) : memory.ToArray();
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(bytes) });
        }
    }

    private static void RewriteArchiveWithAdditionalEntry(string source, string target, string entryName, byte[] bytes)
    {
        using var input = File.OpenRead(source);
        using var gzipIn = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new TarReader(gzipIn);
        using var output = File.Create(target);
        using var gzipOut = new GZipStream(output, CompressionLevel.Optimal);
        using var writer = new TarWriter(gzipOut, TarEntryFormat.Pax);
        while (reader.GetNextEntry() is { } entry)
        {
            using var memory = new MemoryStream();
            entry.DataStream!.CopyTo(memory);
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry.Name) { DataStream = new MemoryStream(memory.ToArray()) });
        }
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(bytes) });
    }

    // ------------------------------------------------------------ same vault

    [Fact]
    public async Task A_snapshot_is_restored_onto_the_sealed_node_in_place_with_the_boot_store_told_before_and_after_and_no_plain_file_meanwhile()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        var original = DisplayName(node.Factory);
        SetDisplayName(node.Factory, Changed);
        string? nameWhenBeforeRan = null;
        var hooks = new RecordingHooks(() =>
        {
            nameWhenBeforeRan = DisplayName(node.Factory);
            return Task.CompletedTask;
        });
        node.Snapshots.SealedHooks = hooks;
        var staging = SnapshotStaging.DirIn(node.Dir);
        Directory.CreateDirectory(staging);
        using var watch = new PlainFileWatch([staging], template.Canaries);

        var outcome = await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);
        watch.Stop();

        outcome.Standalone.Should().BeTrue("every restore of this route makes a new node (release 2.12, plan R2)");
        DisplayName(node.Factory).Should().Be(original, "the snapshot's database is the node's now");
        hooks.Calls.Should().Equal("before", "after");
        nameWhenBeforeRan.Should().Be(Changed, "the boot store is told before the file is replaced");
        hooks.StagedSlots.Should().BeGreaterThan(0);
        hooks.StagedDek.Should().Equal(node.CopyDek(), "the snapshot is of this vault: its slots hand out this vault's master key");
        watch.Seen.Keys.Should().NotBeEmpty("the watch saw the extraction folder");
        watch.Plain.Should().BeEmpty("the extracted container and the staging copy are never a plain database");
        watch.CanaryHits.Should().BeEmpty();
        StagingIsEmpty(node.Dir).Should().BeTrue();
        VaultStoreFiles.HasSqliteMagic(Path.Combine(node.Dir, "beememorybank.db")).Should().BeFalse("the live file is still sealed");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_article").Should().BeGreaterThan(0);
        MetadataCanaries.ScanDirectory(node.Dir, template.Canaries).Should().BeEmpty("nothing in the data directory holds a canary in clear");
    }

    [Fact]
    public async Task A_standalone_restore_on_the_sealed_node_gives_it_a_new_identity_sealed_under_the_snapshots_master_key()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        var hooks = new RecordingHooks();
        node.Snapshots.SealedHooks = hooks;
        string oldNodeId;
        using (var c = node.Factory.CreateConnection()) oldNodeId = c.ExecuteScalar<string>("SELECT node_id FROM tbl_node_identity")!;

        var outcome = await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);

        outcome.Standalone.Should().BeTrue();
        outcome.NewNodeId.Should().NotBeNull();
        using (var c = node.Factory.CreateConnection())
        {
            c.ExecuteScalar<string>("SELECT node_id FROM tbl_node_identity").Should().Be(outcome.NewNodeId.ToString()).And.NotBe(oldNodeId);
            c.ExecuteScalar<long>("SELECT ed25519_private_key_v FROM tbl_node_identity").Should().Be(1, "the new private key is wrapped under the master DEK");
            c.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_event").Should().Be(0, "the originator's event log is wiped");
        }
        hooks.Calls.Should().Equal("before", "after");
        hooks.StagedDek.Should().Equal(node.CopyDek());
        VaultStoreFiles.HasSqliteMagic(Path.Combine(node.Dir, "beememorybank.db")).Should().BeFalse();
        StagingIsEmpty(node.Dir).Should().BeTrue();
    }

    [Fact]
    public async Task An_encrypted_node_without_boot_store_hooks_refuses_to_restore_and_the_live_vault_is_untouched()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        SetDisplayName(node.Factory, Changed);

        var act = async () => await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unlock material*");
        DisplayName(node.Factory).Should().Be(Changed);
        StagingIsEmpty(node.Dir).Should().BeTrue();
    }

    /// <summary>BMB-304: a node that cannot hold the snapshot's database in memory says which limit would do, before it replaces anything.</summary>
    [Fact]
    public async Task A_node_with_less_memory_than_the_snapshots_database_needs_refuses_the_restore_naming_the_limit_and_the_live_vault_is_untouched()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        SetDisplayName(node.Factory, Changed);
        var hooks = new RecordingHooks();
        node.Snapshots.SealedHooks = hooks;
        // The test's ceiling is half the database: the fixture really is larger than it (the refusal is the database's, not only the slack's).
        var dbSize = new FileInfo(Path.Combine(node.Dir, "beememorybank.db")).Length;
        node.Snapshots.FreeMemoryOverride = dbSize / 2;
        (dbSize / 2).Should().BeLessThan(dbSize);

        var act = async () => await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);

        var ex = (await act.Should().ThrowAsync<NotEnoughMemoryException>()).Which;
        ex.Message.Should().Contain("Opening the database of a snapshot needs about").And.Contain("MB free")
            .And.Contain($"to at least {ex.RecommendedLimitBytes / (1024 * 1024)} MB").And.Contain("Nothing was changed");
        hooks.Calls.Should().BeEmpty("the boot store is not told anything before the memory is known to be there");
        DisplayName(node.Factory).Should().Be(Changed, "the live vault is untouched");
        StagingIsEmpty(node.Dir).Should().BeTrue();

        // The ceiling lifted, the same snapshot restores.
        node.Snapshots.FreeMemoryOverride = null;
        await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);
        DisplayName(node.Factory).Should().NotBe(Changed);
    }

    [Fact]
    public async Task A_snapshot_with_a_plain_database_is_refused_by_an_encrypted_node_before_anything_is_extracted()
    {
        var (root, plainDir, plainFactory, _, plainSnapshots) = await SealedNode.CreatePlainAsync(template);
        try
        {
            var plainInfo = await plainSnapshots.CreateAsync(filterSecrets: false, sign: false, encryptDb: false);
            using var node = await SealedNode.CreateAsync(template);
            Directory.CreateDirectory(node.Snapshots.SnapshotsDir);
            File.Copy(plainSnapshots.GetSnapshotPath(plainInfo.FileName), Path.Combine(node.Snapshots.SnapshotsDir, plainInfo.FileName));
            node.Snapshots.SealedHooks = new RecordingHooks();
            var staging = SnapshotStaging.DirIn(node.Dir);
            Directory.CreateDirectory(staging);
            using var watch = new PlainFileWatch([staging], template.Canaries);

            var act = async () => await node.Snapshots.RestoreAsync(plainInfo.FileName, masterPassword: SealedNodeTemplate.Password);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not encrypted*");
            watch.Stop();
            watch.Plain.Should().BeEmpty();
            watch.CanaryHits.Should().BeEmpty();
            StagingIsEmpty(node.Dir).Should().BeTrue();
            plainDir.Should().NotBeNull();
        }
        finally
        {
            DropPlainNode(root, plainFactory);
        }
    }

    [Fact]
    public async Task A_sealed_restore_rejects_a_plain_companion_after_an_encrypted_canonical_database_before_extraction()
    {
        var (root, plainDir, plainFactory, _, _) = await SealedNode.CreatePlainAsync(template);
        try
        {
            using var node = await SealedNode.CreateAsync(template);
            var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
            var archive = node.Snapshots.GetSnapshotPath(info.FileName);
            var tamperedName = "sealed-with-plain-companion.tar.gz";
            var tampered = Path.Combine(node.Snapshots.SnapshotsDir, tamperedName);
            RewriteArchiveWithAdditionalEntry(archive, tampered, "extra.sqlite", ReadSharedBytes(Path.Combine(plainDir, "beememorybank.db")));

            node.Snapshots.SealedHooks = new RecordingHooks();
            SetDisplayName(node.Factory, Changed);
            var staging = SnapshotStaging.DirIn(node.Dir);
            Directory.CreateDirectory(staging);
            using var watch = new PlainFileWatch([staging], template.Canaries);

            var act = async () => await node.Snapshots.RestoreAsync(tamperedName, masterPassword: SealedNodeTemplate.Password);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not encrypted*");
            watch.Stop();
            watch.Plain.Should().BeEmpty("the companion is rejected before any regular member is extracted");
            DisplayName(node.Factory).Should().Be(Changed);
            StagingIsEmpty(node.Dir).Should().BeTrue();
        }
        finally
        {
            DropPlainNode(root, plainFactory);
        }
    }

    [Fact]
    public async Task A_join_import_from_a_snapshot_of_the_sealed_node_attaches_the_staged_copy_without_a_key_clause_and_leaves_no_plain_file()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 1);
        var path = node.Snapshots.GetSnapshotPath(info.FileName);
        var identity = (await node.NodeRepo.GetAsync())!;
        var articles = Count(node.Factory, "SELECT COUNT(*) FROM tbl_article");
        var staging = SnapshotStaging.DirIn(node.Dir);
        Directory.CreateDirectory(staging);
        using var watch = new PlainFileWatch([staging], template.Canaries);

        var (cpSeq, _) = await node.Snapshots.RestoreForJoinAsync(path, await File.ReadAllBytesAsync(path + ".sig"), identity.Ed25519PublicKey);
        watch.Stop();

        cpSeq.Should().Be(1);
        watch.Plain.Should().BeEmpty();
        watch.CanaryHits.Should().BeEmpty();
        StagingIsEmpty(node.Dir).Should().BeTrue();
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_article").Should().Be(articles, "importing a node's own rows changes nothing");
    }

    /// <summary>The database entry of a snapshot archive, written beside the staging folder the way a restore extracts it (the container of a sealed node).</summary>
    private static async Task<string> ExtractContainerAsync(string snapshotPath, string folder)
    {
        Directory.CreateDirectory(folder);
        var extracted = Path.Combine(folder, "beememorybank.db");
        await using var file = File.OpenRead(snapshotPath);
        await using var gz = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (await tar.GetNextEntryAsync() is { } entry)
        {
            if (!entry.Name.EndsWith("beememorybank.db", StringComparison.OrdinalIgnoreCase)) continue;
            await using var output = File.Create(extracted);
            await entry.DataStream!.CopyToAsync(output);
            return extracted;
        }
        throw new InvalidOperationException("The snapshot has no database entry.");
    }

    /// <summary>
    /// BMB-304: a join import of a sealed node's snapshot could not put its finished staging copy over the extracted container on Windows (the
    /// move answered "access denied"): a destination with the read-only attribute, or one that a scanner has open for a moment, is replaced all the same.
    /// </summary>
    [WindowsOnlyTheory]
    [InlineData("read-only")]
    [InlineData("open without sharing delete for a moment")]
    public async Task The_sealed_staging_copy_replaces_an_extracted_container_that_is_read_only_or_briefly_open(string state)
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        var articles = Count(node.Factory, "SELECT COUNT(*) FROM tbl_article");
        var folder = Path.Combine(SnapshotStaging.DirIn(node.Dir), "g4-" + Guid.NewGuid().ToString("N"));
        var extracted = await ExtractContainerAsync(node.Snapshots.GetSnapshotPath(info.FileName), folder);
        FileStream? holder = null;
        Task? release = null;
        if (state == "read-only") File.SetAttributes(extracted, FileAttributes.ReadOnly);
        else
        {
            holder = new FileStream(extracted, FileMode.Open, FileAccess.Read, FileShare.Read);
            release = Task.Run(async () => { await Task.Delay(400); holder.Dispose(); });
        }

        await node.Snapshots.DecryptDbIfNeededAsync(extracted);
        if (release is not null) await release;

        using (var conn = node.Factory.OpenFile(extracted))
            conn.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_article").Should().Be(articles, "the file now under that name is the sealed copy of the snapshot's database");
        File.Exists(extracted + ".sealing").Should().BeFalse();
        SqliteConnection.ClearAllPools();
    }

    [WindowsOnlyFact]
    public async Task The_sealed_staging_copy_retries_the_rename_when_the_extracted_container_is_held_open()
    {
        using var node = await SealedNode.CreateAsync(template);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        var articles = Count(node.Factory, "SELECT COUNT(*) FROM tbl_article");
        var folder = Path.Combine(SnapshotStaging.DirIn(node.Dir), "g4-retry-" + Guid.NewGuid().ToString("N"));
        var extracted = await ExtractContainerAsync(node.Snapshots.GetSnapshotPath(info.FileName), folder);
        FileStream? holder = new(extracted, FileMode.Open, FileAccess.Read, FileShare.Read);
        var logger = new ReleaseOnWarningLogger(() =>
        {
            holder?.Dispose();
            holder = null;
        });
        var snapshots = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            logger: logger, keys: new SessionSnapshotKeyOperations(node.Session));

        try
        {
            await snapshots.DecryptDbIfNeededAsync(extracted);
        }
        finally
        {
            holder?.Dispose();
        }

        logger.Warnings.Should().BeGreaterThanOrEqualTo(1, "the outer retry loop must log a warning before retrying the blocked rename");
        logger.Messages.Should().Contain(m => m.Contains("Database file swap blocked", StringComparison.OrdinalIgnoreCase));
        holder.Should().BeNull("the file handle is released when the retry loop logs its first warning");
        using (var conn = node.Factory.OpenFile(extracted))
            conn.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_article").Should().Be(articles, "the file now under that name is the sealed copy of the snapshot's database");
        File.Exists(extracted + ".sealing").Should().BeFalse();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_network_restore_replaces_the_replicated_tables_of_the_sealed_node_from_a_snapshot_through_a_staged_copy()
    {
        using var node = await SealedNode.CreateAsync(template);
        var nodeWithShield = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        var info = await nodeWithShield.CreateAsync(filterSecrets: false, sign: false);
        var folders = Count(node.Factory, "SELECT COUNT(*) FROM tbl_folder");
        using (var c = node.Factory.CreateConnection()) c.Execute("UPDATE tbl_folder SET name = 'renamed after the snapshot'");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_folder WHERE name = 'renamed after the snapshot'").Should().Be(folders);
        var self = (await node.NodeRepo.GetAsync())!;
        var restoreEvent = new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow,
        };
        var staging = SnapshotStaging.DirIn(node.Dir);
        Directory.CreateDirectory(staging);
        using var watch = new PlainFileWatch([staging], template.Canaries);

        await nodeWithShield.ApplyNetworkRestoreAsync(nodeWithShield.GetSnapshotPath(info.FileName),
            new RestoreNetworkEventPayload("hash", "ts", 1, "exp", "https://example.invalid/x", false), restoreEvent);
        watch.Stop();

        Count(node.Factory, "SELECT COUNT(*) FROM tbl_folder WHERE name = 'renamed after the snapshot'").Should().Be(0, "the folder names are the snapshot's again");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_folder").Should().Be(folders);
        watch.Plain.Should().BeEmpty();
        watch.CanaryHits.Should().BeEmpty();
        StagingIsEmpty(node.Dir).Should().BeTrue();
        MetadataCanaries.ScanDirectory(node.Dir, template.Canaries).Should().BeEmpty();
    }

    [Fact]
    public async Task The_restore_hooks_over_the_mirror_write_the_wrapper_and_one_pending_door_per_slot_and_per_agent_and_rewrite_after()
    {
        using var node = await SealedNode.CreateAsync(template);
        var slotCount = (int)Count(node.Factory, "SELECT COUNT(*) FROM tbl_key_slot");
        var firstSlot = Count(node.Factory, "SELECT MIN(slot_id) FROM tbl_key_slot");
        var ownerId = Count(node.Factory, "SELECT id FROM tbl_user LIMIT 1");
        using (var c = node.Factory.CreateConnection())
        {
            c.Execute(@"INSERT INTO tbl_agent (name, key_prefix, key_hash, encrypted_dek, dek_iv, kdf_version, salt, status, created_at, owner_user_id)
                        VALUES ('agent-a', 'bee_x', 'hash-a', randomblob(48), randomblob(12), 1, randomblob(16), 'A', '2026-01-01', @owner),
                               ('agent-b', 'bee_y', 'hash-b', NULL, NULL, 0, NULL, 'A', '2026-01-01', @owner),
                               ('agent-c', 'bee_z', 'hash-c', randomblob(48), randomblob(12), 1, randomblob(16), 'D', '2026-01-01', @owner)", new { owner = ownerId });
        }
        var staging = Path.Combine(node.Dir, "staged-copy.tmp");
        using (var c = (SqliteConnection)node.Factory.CreateConnection()) c.Execute($"VACUUM INTO '{staging}'");
        var mirror = new RecordingMirror();
        var dek = node.CopyDek();

        using (var staged = node.Factory.OpenFile(staging))
        {
            var hooks = new MirrorRestoreHooks(mirror);
            await hooks.BeforeSwapAsync(staged, dek, CancellationToken.None);
            await hooks.AfterSwapAsync(CancellationToken.None);
        }

        mirror.Calls.Should().Equal(["wrapper", .. Enumerable.Repeat("door:slot", slotCount), "door:agent", "rewrite"]);
        mirror.Wrapper.Should().Equal(dek);
        mirror.Doors.Should().HaveCount(slotCount + 1);
        var slot = mirror.Doors.First(d => d.Kind == "slot" && d.SourceId == firstSlot);
        slot.SlotType.Should().Be("user");
        slot.Salt.Should().NotBeNull();
        slot.ArgonMemory.Should().BeGreaterThan(0);
        var agent = mirror.Doors.Single(d => d.Kind == "agent");
        agent.KeyHash.Should().Be("hash-a", "only an active agent with a wrapped key is a door");
        agent.KdfVersion.Should().Be(1);
    }

    private sealed class RecordingMirror : IUnlockMaterialMirror
    {
        public List<string> Calls { get; } = [];
        public List<PendingDoor> Doors { get; } = [];
        public byte[]? Wrapper { get; private set; }

        public Task RewriteAsync(CancellationToken ct = default)
        {
            Calls.Add("rewrite");
            return Task.CompletedTask;
        }

        public Task AddPendingDoorAsync(PendingDoor door, CancellationToken ct = default)
        {
            Calls.Add("door:" + door.Kind);
            Doors.Add(door);
            return Task.CompletedTask;
        }

        public Task RetireDoorAsync(string kind, long sourceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task AddDbKeyWrapperAsync(byte[] masterDek, CancellationToken ct = default)
        {
            Calls.Add("wrapper");
            Wrapper = (byte[])masterDek.Clone();
            return Task.CompletedTask;
        }

        public Task WriteNewBootStoreAsync(string bootPath, IDbConnectionFactory vault, byte[] databaseKey, int dbkGeneration,
            IReadOnlyList<byte[]> masterDeks, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------ server auto-unlock is never restored (11.2 item 2)

    private const string ServerSlot = "server_auto_unlock";

    private static void InsertServerSlot(DbConnectionFactory factory)
    {
        using var c = factory.CreateConnection();
        c.Execute(@"INSERT INTO tbl_key_slot (slot_type, encrypted_master_dek, iv, salt, argon_memory, argon_iterations, argon_parallelism, created_at)
                    VALUES ('server_auto_unlock', randomblob(48), randomblob(12), NULL, NULL, NULL, NULL, '2026-01-01')");
    }

    [Fact]
    public async Task A_server_auto_unlock_slot_in_a_snapshot_does_not_arrive_in_either_restore_mode_on_an_encrypted_node()
    {
        using var node = await SealedNode.CreateAsync(template);
        var mirror = new RecordingMirror();
        node.Snapshots.SealedHooks = new MirrorRestoreHooks(mirror);
        var others = Count(node.Factory, "SELECT COUNT(*) FROM tbl_key_slot");
        InsertServerSlot(node.Factory);
        var info = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        Count(node.Factory, $"SELECT COUNT(*) FROM tbl_key_slot WHERE slot_type = '{ServerSlot}'").Should().Be(1, "the snapshot was made while the checkbox was on");

        await node.Snapshots.RestoreAsync(info.FileName, masterPassword: SealedNodeTemplate.Password);

        Count(node.Factory, $"SELECT COUNT(*) FROM tbl_key_slot WHERE slot_type = '{ServerSlot}'").Should().Be(0, "restore of this node only");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_key_slot").Should().Be(others, "every other slot arrived");
        mirror.Doors.Should().NotContain(d => d.SlotType == ServerSlot, "no pending door for it");
        mirror.Doors.Count(d => d.Kind == "slot").Should().Be((int)others);

        InsertServerSlot(node.Factory);
        var second = await node.Snapshots.CreateAsync(filterSecrets: false, sign: false);
        await node.Snapshots.RestoreAsync(second.FileName, masterPassword: SealedNodeTemplate.Password);
        Count(node.Factory, $"SELECT COUNT(*) FROM tbl_key_slot WHERE slot_type = '{ServerSlot}'").Should().Be(0, "a second restore");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_key_slot").Should().Be(others);
    }

    [Fact]
    public async Task A_network_restore_imports_no_key_slot_and_leaves_the_slot_this_server_enabled_alone()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        var info = await service.CreateAsync(filterSecrets: false, sign: false);
        InsertServerSlot(node.Factory);
        var self = (await node.NodeRepo.GetAsync())!;

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(info.FileName),
            new RestoreNetworkEventPayload("hash", "ts", 1, "exp", "https://example.invalid/x", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        Count(node.Factory, $"SELECT COUNT(*) FROM tbl_key_slot WHERE slot_type = '{ServerSlot}'").Should().Be(1, "key slots are not replicated: nothing arrived, nothing left");
    }

    [Fact]
    public async Task A_network_restore_forgets_what_the_search_index_and_vectors_were_built_from()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        var info = await service.CreateAsync(filterSecrets: false, sign: false);
        // Recorded for the articles as they are now: after the restore the same versions come back over an index and vectors
        // that were built from whatever was here in between.
        using (var c = node.Factory.CreateConnection())
        {
            c.Execute(@"INSERT INTO tbl_search_state (article_id, indexed_lamport, indexed_source, indexed_remote_version,
                            embedded_lamport, embedded_source, embedded_remote_version)
                        SELECT id, lamport_ts, source_node_id, remote_version, lamport_ts, source_node_id, remote_version FROM tbl_article");
            c.Execute(@"INSERT INTO tbl_article_chunk_embedding (article_id, chunk_index, projection, scale, model_version)
                        SELECT id, 0, zeroblob(4), 1.0, 'm1' FROM tbl_article LIMIT 1");
        }
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_search_state").Should().BeGreaterThan(0);
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_article_chunk_embedding").Should().Be(1);
        var self = (await node.NodeRepo.GetAsync())!;

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(info.FileName),
            new RestoreNetworkEventPayload("hash", "ts", 1, "exp", "https://example.invalid/x", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        Count(node.Factory, "SELECT COUNT(*) FROM tbl_search_state").Should().Be(0, "every article has to be indexed and embedded again");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_article_chunk_embedding").Should().Be(0, "chunk vectors from before the restore must not remain");
    }

    [Fact]
    public async Task A_network_restore_merges_the_retired_links_and_never_drops_one_written_since_the_snapshot()
    {
        // 2.12 (plan R1): tbl_dek_retired_link only grows; a restore from an older snapshot keeps the links written after it.
        using var node = await SealedNode.CreateAsync(template);
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        static void Link(DbConnectionFactory f, string commit) =>
            f.CreateConnection().Execute(
                @"INSERT INTO tbl_dek_retired_link (commit_id, author_node_id, old_fingerprint, new_fingerprint, wrapped, iv, created_at)
                  VALUES (@commit, 'author', 'old', 'new', zeroblob(49), zeroblob(12), 'now')", new { commit });
        Link(node.Factory, "in-the-snapshot");
        var info = await service.CreateAsync(filterSecrets: false, sign: false);
        Link(node.Factory, "written-since");
        var self = (await node.NodeRepo.GetAsync())!;

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(info.FileName),
            new RestoreNetworkEventPayload("hash", "ts", 1, "exp", "https://example.invalid/x", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        Count(node.Factory, "SELECT COUNT(*) FROM tbl_dek_retired_link").Should().Be(2, "merged, not replaced");
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_dek_retired_link WHERE commit_id = 'written-since'").Should().Be(1);
        SnapshotTables.Monotonic.Should().BeSubsetOf(SnapshotTables.Replicated);
    }

    /// <summary>
    /// Release 2.12 (plan WS-D, R2): a network restore keeps this node's identity as it is NOW (the key it re-keyed to after the snapshot,
    /// not the one in the snapshot) and merges the key history: a retired key recorded since the snapshot stays retired.
    /// </summary>
    [Fact]
    public async Task A_network_restore_keeps_the_current_identity_key_and_merges_the_key_history()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        var self = (await node.NodeRepo.GetAsync())!;
        static void History(DbConnectionFactory f, string nodeId, long counter, byte[] oldKey, byte[] newKey) =>
            f.CreateConnection().Execute(
                @"INSERT INTO tbl_node_key_history (node_id, counter, public_key, new_public_key, valid_until_lamport, rotation_event_id,
                      old_key_proof, new_key_proof, created_at)
                  VALUES (@nodeId, @counter, @oldKey, @newKey, @counter, @rid, zeroblob(64), zeroblob(64), 'now')",
                new { nodeId, counter, oldKey, newKey, rid = Guid.NewGuid().ToString() });
        var keyInSnapshot = self.Ed25519PublicKey;
        var between = RandomNumberGenerator.GetBytes(32);
        var current = RandomNumberGenerator.GetBytes(32);
        History(node.Factory, self.NodeId.ToString(), 1, RandomNumberGenerator.GetBytes(32), keyInSnapshot);
        var info = await service.CreateAsync(filterSecrets: false, sign: false);
        // Two re-keys after the snapshot: the history grows, and the identity row carries the newest key.
        History(node.Factory, self.NodeId.ToString(), 2, keyInSnapshot, between);
        History(node.Factory, self.NodeId.ToString(), 3, between, current);
        using (var c = node.Factory.CreateConnection())
            c.Execute("UPDATE tbl_node_identity SET ed25519_public_key = @current", new { current });

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(info.FileName),
            new RestoreNetworkEventPayload("hash", "ts", 1, "exp", "https://example.invalid/x", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        using (var c = node.Factory.CreateConnection())
        {
            Guid.Parse(c.ExecuteScalar<string>("SELECT node_id FROM tbl_node_identity")!).Should().Be(self.NodeId, "the node keeps its id");
            c.ExecuteScalar<byte[]>("SELECT ed25519_public_key FROM tbl_node_identity").Should().Equal(current,
                "the node keeps the key it signs with now, never the one in the snapshot");
        }
        Count(node.Factory, "SELECT COUNT(*) FROM tbl_node_key_history").Should().Be(3, "merged, not replaced: the re-keys since the snapshot stay");
        SnapshotTables.Monotonic.Should().Contain("tbl_node_key_history");
    }

    [Fact]
    public async Task A_network_restore_merges_tbl_accounts_home_by_newest_version_and_never_rolls_back()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), keys: new SessionSnapshotKeyOperations(node.Session));
        var self = (await node.NodeRepo.GetAsync())!;
        var home1 = Guid.NewGuid();
        var home2 = Guid.NewGuid();
        var home3 = Guid.NewGuid();

        void WriteHome(Guid homeId, long ts, Guid src)
        {
            using var conn = node.Factory.CreateConnection();
            conn.Execute(
                @"INSERT INTO tbl_accounts_home (id, node_id, lamport_ts, source_node_id, event_id, updated_at)
                  VALUES (1, @NodeId, @Ts, @Src, @Evt, @At)
                  ON CONFLICT(id) DO UPDATE SET node_id = excluded.node_id, lamport_ts = excluded.lamport_ts,
                      source_node_id = excluded.source_node_id, event_id = excluded.event_id, updated_at = excluded.updated_at",
                new { NodeId = homeId.ToString("D"), Ts = ts, Src = src.ToString("D"), Evt = Guid.NewGuid().ToString("D"), At = DateTime.UtcNow.ToString("O") });
        }

        // Snapshot 3 has no tbl_accounts_home row at all.
        var emptySnap = await service.CreateAsync(filterSecrets: false, sign: false);

        // Snapshot 1 has (home1, ts=5); Snapshot 2 has (home3, ts=20).
        WriteHome(home1, 5, home1);
        var olderSnap = await service.CreateAsync(filterSecrets: false, sign: false);
        WriteHome(home3, 20, home3);
        var newerSnap = await service.CreateAsync(filterSecrets: false, sign: false);

        // Local advances to (home2, ts=10), then restores olderSnap (ts=5): must stay home2, ts=10.
        WriteHome(home2, 10, home2);
        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(olderSnap.FileName),
            new RestoreNetworkEventPayload("hash1", "ts1", 1, "exp", "https://example.invalid/1", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        using (var conn = node.Factory.CreateConnection())
        {
            var row = conn.QuerySingle<(string NodeId, long Ts)>("SELECT node_id, lamport_ts FROM tbl_accounts_home WHERE id = 1");
            row.NodeId.Should().Be(home2.ToString("D"));
            row.Ts.Should().Be(10);
        }

        // Restoring emptySnap (missing row) also must not erase (home2, ts=10).
        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(emptySnap.FileName),
            new RestoreNetworkEventPayload("hash2", "ts2", 1, "exp", "https://example.invalid/2", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 101, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        using (var conn = node.Factory.CreateConnection())
        {
            var row = conn.QuerySingle<(string NodeId, long Ts)>("SELECT node_id, lamport_ts FROM tbl_accounts_home WHERE id = 1");
            row.NodeId.Should().Be(home2.ToString("D"));
            row.Ts.Should().Be(10);
        }

        // Restoring newerSnap (home3, ts=20) merges the newer version cleanly.
        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(newerSnap.FileName),
            new RestoreNetworkEventPayload("hash3", "ts3", 1, "exp", "https://example.invalid/3", false),
            new SyncEvent { EventId = Guid.NewGuid(), NodeId = self.NodeId, LamportTs = 102, EventType = "restore_network", ProtocolVersion = 1, CreatedAt = DateTime.UtcNow });

        using (var conn = node.Factory.CreateConnection())
        {
            var row = conn.QuerySingle<(string NodeId, long Ts)>("SELECT node_id, lamport_ts FROM tbl_accounts_home WHERE id = 1");
            row.NodeId.Should().Be(home3.ToString("D"));
            row.Ts.Should().Be(20);
        }
    }

    // ------------------------------------------------------------ the key envelope (10.7)

    // ------------------------------------------------------------ the live file is replaced behind the barrier

    private sealed record HeldRun(bool Quiesced, bool CompletedWhileHeld, bool LiveChangedWhileHeld, Exception? Failure);

    /// <summary>
    /// Runs <paramref name="operation"/> while this test holds one connection to the live database, and reports what the factory showed: whether the
    /// file-switch barrier was taken (<see cref="DbConnectionFactory.IsQuiescing"/>), whether the operation finished with the connection still held, and
    /// whether the live file's bytes changed meanwhile. The connection is returned afterwards, so the operation's drain can converge.
    /// </summary>
    private static async Task<HeldRun> RunWithAConnectionHeldAsync(DbConnectionFactory factory, string livePath, Func<Task> operation, bool returnTheConnection = true)
    {
        var held = factory.CreateConnection();
        held.ExecuteScalar<long>("SELECT 1");
        var before = SHA256.HashData(ReadSharedBytes(livePath));
        var running = Task.Run(operation);
        var quiesced = false;
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until && !running.IsCompleted)
        {
            if (factory.IsQuiescing) { quiesced = true; break; }
            await Task.Delay(20);
        }
        await Task.Delay(300);   // time for a swap to happen if the barrier did not stop it
        var completed = running.IsCompleted;
        var changed = !SHA256.HashData(ReadSharedBytes(livePath)).SequenceEqual(before);
        if (returnTheConnection) held.Dispose();
        Exception? failure = null;
        try { await running; }
        catch (Exception ex) { failure = ex; }
        if (!returnTheConnection) held.Dispose();
        return new HeldRun(quiesced, completed, changed, failure);
    }

    [Fact]
    public async Task A_restore_replaces_the_live_database_only_behind_the_quiesce_barrier_and_waits_for_a_connection_in_use()
    {
        var password = SealedNodeTemplate.Password;
        using var sealedOne = await SealedNode.CreateAsync(template);
        var factory = sealedOne.Factory;
        var snapshots = sealedOne.Snapshots;
        var dir = sealedOne.Dir;
        snapshots.SealedHooks = new RecordingHooks();
        {
            var info = await snapshots.CreateAsync(filterSecrets: false, sign: false);
            var original = DisplayName(factory);
            SetDisplayName(factory, Changed);

            var run = await RunWithAConnectionHeldAsync(factory, Path.Combine(dir, "beememorybank.db"),
                () => snapshots.RestoreAsync(info.FileName, masterPassword: password));

            run.Quiesced.Should().BeTrue("the file is switched behind the factory's quiesce, never under a connection that is still in use");
            run.CompletedWhileHeld.Should().BeFalse("the restore waits for the connection in use");
            run.LiveChangedWhileHeld.Should().BeFalse("the live file is not replaced while a connection of the old generation is open");
            run.Failure.Should().BeNull();
            DisplayName(factory).Should().Be(original, "the restore went through once the connection was returned");
            factory.IsQuiescing.Should().BeFalse("the barrier is released when the swap is done");
        }
    }

    [Fact]
    public async Task A_restore_that_cannot_drain_the_live_connections_changes_nothing_says_so_and_a_later_restore_goes_through()
    {
        var password = SealedNodeTemplate.Password;
        using var sealedOne = await SealedNode.CreateAsync(template);
        var (dir, factory, snapshots) = (sealedOne.Dir, sealedOne.Factory, sealedOne.Snapshots);
        snapshots.SealedHooks = new RecordingHooks();
        {
            var info = await snapshots.CreateAsync(filterSecrets: false, sign: false);
            var original = DisplayName(factory);
            SetDisplayName(factory, Changed);
            snapshots.LiveSwapDrainTimeout = TimeSpan.FromMilliseconds(500);

            var run = await RunWithAConnectionHeldAsync(factory, Path.Combine(dir, "beememorybank.db"),
                () => snapshots.RestoreAsync(info.FileName, masterPassword: password), returnTheConnection: false);

            run.Failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("Nothing was changed");
            run.LiveChangedWhileHeld.Should().BeFalse();
            DisplayName(factory).Should().Be(Changed, "the live database is exactly what it was");
            factory.IsQuiescing.Should().BeFalse("a refused restore releases the barrier");
            StagingIsEmpty(dir).Should().BeTrue();

            snapshots.LiveSwapDrainTimeout = TimeSpan.FromSeconds(30);
            await snapshots.RestoreAsync(info.FileName, masterPassword: password);
            DisplayName(factory).Should().Be(original);
        }
    }

    [LinuxOnlyFact]
    public void ReleaseUnlinkedDatabaseHandles_closes_unlinked_files_from_both_reader_copies()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bmb-release-both-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var appDb = Path.Combine(dir, "beememorybank.db");
            var storageDb = Path.Combine(dir, "chat.db");
            var bytes = (byte[])[.. "SQLite format 3\0"u8, .. new byte[4080]];
            File.WriteAllBytes(appDb, bytes);
            File.WriteAllBytes(storageDb, bytes);

            BeeMemoryBank.AppPaths.DatabaseFileReader.ReadHeader(appDb);
            BeeMemoryBank.Storage.Sealed.VaultStoreFiles.ReadHeader(storageDb);
            File.Delete(appDb);
            File.Delete(storageDb);

            SnapshotService.ReleaseUnlinkedDatabaseHandles();

            var openTargets = Directory.EnumerateFiles("/proc/self/fd")
                .Select(p => { try { return File.ResolveLinkTarget(p, returnFinalTarget: false)?.FullName ?? ""; } catch { return ""; } })
                .ToList();
            openTargets.Should().NotContain(t => t.Contains(appDb, StringComparison.Ordinal),
                "ReleaseUnlinkedDatabaseHandles must release the AppPaths copy's descriptor for a deleted database file");
            openTargets.Should().NotContain(t => t.Contains(storageDb, StringComparison.Ordinal),
                "ReleaseUnlinkedDatabaseHandles must release the Storage copy's descriptor for a deleted database file");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
