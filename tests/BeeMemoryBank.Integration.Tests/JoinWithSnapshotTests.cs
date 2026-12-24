using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Tests.Shared;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Integration.Tests;

public class JoinWithSnapshotTests : IAsyncLifetime
{
    private readonly string _producerDir = Path.Combine(Path.GetTempPath(), $"bmb_join_prod_{Guid.NewGuid():N}");
    private readonly string _joinerDir = Path.Combine(Path.GetTempPath(), $"bmb_join_joiner_{Guid.NewGuid():N}");

    private DbConnectionFactory _producerFactory = null!;
    private DbConnectionFactory _joinerFactory = null!;
    private SnapshotService _producerSnapshot = null!;
    private SnapshotService _joinerSnapshot = null!;
    private NodeIdentityRepository _producerNodeRepo = null!;
    private NodeIdentityRepository _joinerNodeRepo = null!;
    private NullLamportClock _producerClock = null!;
    private NullLamportClock _joinerClock = null!;

    private byte[] _producerPubKey = null!;
    private byte[] _producerPrivKey = null!;
    private Guid _producerNodeId;

    private byte[] _joinerPubKey = null!;
    private byte[] _joinerPrivKey = null!;
    private Guid _joinerNodeId;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();

        Directory.CreateDirectory(_producerDir);
        Directory.CreateDirectory(_joinerDir);

        (_producerPubKey, _producerPrivKey) = Ed25519Signer.GenerateKeyPair();
        _producerNodeId = Guid.NewGuid();
        _producerFactory = DbConnectionFactory.CreateInMemory($"bmb_join_prod_{Guid.NewGuid():N}");
        await new MigrationRunner(_producerFactory).RunMigrationsAsync();
        _producerNodeRepo = new NodeIdentityRepository(_producerFactory);
        _producerClock = new NullLamportClock();
        _producerSnapshot = new SnapshotService(_producerDir, _producerFactory, _producerNodeRepo, _producerClock, keys: new SessionSnapshotKeyOperations(null));

        await _producerNodeRepo.CreateAsync(new NodeIdentity
        {
            NodeId = _producerNodeId,
            DisplayName = "Producer",
            Ed25519PublicKey = _producerPubKey,
            Ed25519PrivateKey = _producerPrivKey,
            CreatedAt = DateTime.UtcNow
        });

        (_joinerPubKey, _joinerPrivKey) = Ed25519Signer.GenerateKeyPair();
        _joinerNodeId = Guid.NewGuid();
        _joinerFactory = DbConnectionFactory.CreateInMemory($"bmb_join_joiner_{Guid.NewGuid():N}");
        await new MigrationRunner(_joinerFactory).RunMigrationsAsync();
        _joinerNodeRepo = new NodeIdentityRepository(_joinerFactory);
        _joinerClock = new NullLamportClock();
        _joinerSnapshot = new SnapshotService(_joinerDir, _joinerFactory, _joinerNodeRepo, _joinerClock, keys: new SessionSnapshotKeyOperations(null));

        await _joinerNodeRepo.CreateAsync(new NodeIdentity
        {
            NodeId = _joinerNodeId,
            DisplayName = "Joiner",
            Ed25519PublicKey = _joinerPubKey,
            Ed25519PrivateKey = _joinerPrivKey,
            CreatedAt = DateTime.UtcNow
        });
    }

    public Task DisposeAsync()
    {
        _producerFactory.Dispose();
        _joinerFactory.Dispose();
        try { Directory.Delete(_producerDir, true); } catch { }
        try { Directory.Delete(_joinerDir, true); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task RestoreForJoinAsync_ImportsDataTables_AndPreservesNodeIdentity()
    {
        await InsertProducerFolderAndArticleAsync();
        await InsertProducerProjectionMatrixAsync();

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 42);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        var (cpSeq, lamportTs) = await _joinerSnapshot.RestoreForJoinAsync(
            snapshotPath, signature, _producerPubKey);

        cpSeq.Should().Be(42);
        lamportTs.Should().BeGreaterOrEqualTo(0);

        using var conn = _joinerFactory.CreateConnection();

        var folderCount = await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_folder");
        folderCount.Should().Be(1);

        var articleCount = await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_article");
        articleCount.Should().Be(1);

        var bodyCount = await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_article_body");
        bodyCount.Should().Be(1);

        var matrixCount = await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_projection_matrix");
        matrixCount.Should().Be(1);

        var eventCount = await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_event");
        eventCount.Should().Be(0);

        var identityId = await conn.QuerySingleAsync<Guid>("SELECT node_id FROM tbl_node_identity");
        identityId.Should().Be(_joinerNodeId, "node_identity must NOT be overwritten by snapshot import");

        // The host had indexed and embedded it, or says so in its old flags: the joiner has done neither, and knows it.
        var state = new ArticleRepository(_joinerFactory, new CallerScopeHolder());
        (await state.GetIndexPendingIdsUnscopedAsync(Guid.NewGuid(), 10)).Should().HaveCount(1);
        (await state.GetEmbeddingPendingAsync("any-model", 10)).Should().HaveCount(1);
        (await conn.QuerySingleAsync<long>("SELECT COUNT(*) FROM tbl_article WHERE index_pending = 1 AND embedding_pending = 1"))
            .Should().Be(1, "the flags of the host do not travel");
    }

    /// <summary>The extracted database is the vault in clear; it is made in the data folder, owner-only, and removed.</summary>
    [Fact]
    public async Task RestoreForJoinAsync_ExtractsInTheDataFoldersStagingFolder_AndLeavesNothingThere()
    {
        await InsertProducerFolderAndArticleAsync();
        var snapshotInfo = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 42);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var signature = await File.ReadAllBytesAsync($"{snapshotPath}.sig");

        await _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, _producerPubKey);

        var staging = BeeMemoryBank.Core.IO.SnapshotStaging.DirIn(_joinerDir);
        Directory.Exists(staging).Should().BeTrue("the extraction folder is made there, not in the OS temp folder");
        Directory.GetFileSystemEntries(staging).Should().BeEmpty();
    }

    [Fact]
    public async Task RestoreForJoinAsync_BadSignature_Throws()
    {
        await InsertProducerFolderAndArticleAsync();

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 10);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);

        var badSig = new byte[64];
        RandomNumberGenerator.Fill(badSig);

        var act = () => _joinerSnapshot.RestoreForJoinAsync(snapshotPath, badSig, _producerPubKey);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Snapshot signature verification failed");
    }

    [Fact]
    public async Task RestoreForJoinAsync_WrongPublicKey_Throws()
    {
        await InsertProducerFolderAndArticleAsync();

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 10);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        var (wrongPubKey, _) = Ed25519Signer.GenerateKeyPair();

        var act = () => _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, wrongPubKey);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Snapshot signature verification failed");
    }

    [Fact]
    public async Task RestoreForJoinAsync_Version2_Throws()
    {
        await InsertProducerFolderAndArticleAsync();

        var snapshotInfo = await _producerSnapshot.CreateAsync(filterSecrets: false, sign: true);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        var act = () => _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, _producerPubKey);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*too old*");
    }

    [Fact]
    public async Task RestoreForJoinAsync_FKViolation_Throws()
    {
        await InsertProducerFolderAndArticleAsync();

        using (var conn = _producerFactory.CreateConnection())
        {
            using var fkOff = conn.CreateCommand();
            fkOff.CommandText = "PRAGMA foreign_keys = OFF";
            fkOff.ExecuteNonQuery();

            using var cmd = conn.CreateCommand();
            // Bodies live in tbl_blob since migration 017; the body row only carries the hash.
            cmd.CommandText = "INSERT OR IGNORE INTO tbl_blob (hash, data, size, created_at) VALUES (sha256(@Body), @Body, length(@Body), @Now); " +
                              "INSERT OR IGNORE INTO tbl_article_body (article_id, ciphertext_hash, iv, encrypted_dek, dek_iv) VALUES (@Id, sha256(@Body), @Iv, @Dek, @DekIv)";
            var now = cmd.CreateParameter(); now.ParameterName = "Now"; now.Value = DateTime.UtcNow.ToString("o"); cmd.Parameters.Add(now);
            var id = cmd.CreateParameter(); id.ParameterName = "Id"; id.Value = Guid.NewGuid(); cmd.Parameters.Add(id);
            var body = cmd.CreateParameter(); body.ParameterName = "Body"; body.Value = new byte[] { 0xFF }; cmd.Parameters.Add(body);
            var iv = cmd.CreateParameter(); iv.ParameterName = "Iv"; iv.Value = new byte[12]; cmd.Parameters.Add(iv);
            var dek = cmd.CreateParameter(); dek.ParameterName = "Dek"; dek.Value = new byte[48]; cmd.Parameters.Add(dek);
            var dekIv = cmd.CreateParameter(); dekIv.ParameterName = "DekIv"; dekIv.Value = new byte[12]; cmd.Parameters.Add(dekIv);
            cmd.ExecuteNonQuery();

            using var fkOn = conn.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON";
            fkOn.ExecuteNonQuery();
        }

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 10);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        var act = () => _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, _producerPubKey);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Foreign key violations*");
    }

    [Fact]
    public async Task RestoreForJoinAsync_AnAttachmentThatWaitsForItsArticle_StillWaitsForIt()
    {
        await InsertProducerFolderAndArticleAsync();
        var article = Guid.NewGuid();
        var media = new BeeMemoryBank.Core.Models.Media
        {
            Id = Guid.NewGuid(), FileName = "a.png", ContentType = "image/png", FileSize = 3, EncryptedDek = [1], DekIV = [2], IV = [3],
            Status = "A", LamportTs = 1, UploadedBy = BeeMemoryBank.Core.Models.Media.AwaitingByCreate(article), CreatedAt = DateTime.UtcNow.AddDays(-2),
        };
        await new MediaRepository(_producerFactory, new CallerScopeHolder()).CreateAsync(media);
        var snapshotInfo = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 42);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);

        await _joinerSnapshot.RestoreForJoinAsync(snapshotPath, await File.ReadAllBytesAsync($"{snapshotPath}.sig"), _producerPubKey);

        var joined = new MediaRepository(_joinerFactory, new CallerScopeHolder());
        (await joined.GetOrphanedOlderThanAsync(DateTime.UtcNow.AddHours(-23))).Should()
            .BeEmpty("the joiner has not had a chance to receive the article yet");
        (await joined.GetByIdAsync(media.Id))!.UploadedBy.Should().Be(BeeMemoryBank.Core.Models.Media.AwaitingByCreate(article));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("link")]
    public async Task RestoreForJoinAsync_AnAttachmentWhoseArticleTheSnapshotHas_IsLinked(string how)
    {
        var article = await InsertProducerFolderAndArticleAsync();
        var media = new BeeMemoryBank.Core.Models.Media
        {
            Id = Guid.NewGuid(), FileName = "a.png", ContentType = "image/png", FileSize = 3, EncryptedDek = [1], DekIV = [2], IV = [3],
            Status = "A", LamportTs = 1, CreatedAt = DateTime.UtcNow,
            UploadedBy = how == "create" ? BeeMemoryBank.Core.Models.Media.AwaitingByCreate(article)
                : BeeMemoryBank.Core.Models.Media.AwaitingByLink(article),
        };
        await new MediaRepository(_producerFactory, new CallerScopeHolder()).CreateAsync(media);
        var snapshotInfo = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 42);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);

        await _joinerSnapshot.RestoreForJoinAsync(snapshotPath, await File.ReadAllBytesAsync($"{snapshotPath}.sig"), _producerPubKey);

        (await new MediaRepository(_joinerFactory, new CallerScopeHolder()).GetByIdAsync(media.Id))!.ArticleId.Should().Be(article);
    }

    [Fact]
    public async Task RestoreForJoinAsync_OrphanMediaCleaned()
    {
        var fakeMediaDir = Path.Combine(_joinerDir, "media");
        Directory.CreateDirectory(fakeMediaDir);
        var fakeGuid = Guid.NewGuid();
        await File.WriteAllBytesAsync(Path.Combine(fakeMediaDir, $"{fakeGuid}.enc"), [1, 2, 3]);

        await InsertProducerFolderAndArticleAsync();

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 10);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        await _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, _producerPubKey);

        File.Exists(Path.Combine(fakeMediaDir, $"{fakeGuid}.enc")).Should().BeFalse(
            "orphan media file not registered in tbl_media should be deleted after import");
    }

    [Fact]
    public async Task RestoreForJoinAsync_MigrationVersionMismatch_Throws()
    {
        await InsertProducerFolderAndArticleAsync();

        using (var conn = _producerFactory.CreateConnection())
        {
            await conn.ExecuteAsync("DROP TRIGGER IF EXISTS trg_migration_ledger_guard"); // the guard against old programs; a test forges a newer schema
            await conn.ExecuteAsync("DELETE FROM tbl_migration WHERE version > 0");
            await conn.ExecuteAsync("INSERT INTO tbl_migration (version, filename, applied_at, updated_at) VALUES (999, @File, @At, @At)",
                new { File = "999_test.sql", At = DateTime.UtcNow });
        }

        var snapshotInfo = await _producerSnapshot.CreateAsync(
            filterSecrets: true, sign: true, cpSequenceNum: 10);
        var snapshotPath = _producerSnapshot.GetSnapshotPath(snapshotInfo.FileName);
        var sigPath = $"{snapshotPath}.sig";
        var signature = await File.ReadAllBytesAsync(sigPath);

        var act = () => _joinerSnapshot.RestoreForJoinAsync(snapshotPath, signature, _producerPubKey);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*schema version*Upgrade this node first*");
    }

    // ---- BMB-314: the number in the manifest means the same before and after the squash ----------------------------------------------

    /// <summary>The ledger of a 2.6.1 node: the 39 rows of the old chain (highest version 40) in place of the baseline's one row.</summary>
    private static async Task MakeLedgerThatOfA261NodeAsync(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        await conn.ExecuteAsync("DROP TRIGGER IF EXISTS trg_migration_ledger_guard");
        await conn.ExecuteAsync("DELETE FROM tbl_migration");
        foreach (var (version, name) in LegacyMigrationChain.LedgerRows)
            await conn.ExecuteAsync("INSERT INTO tbl_migration (version, filename, applied_at, updated_at) VALUES (@version, @name, @at, @at)",
                new { version, name, at = DateTime.UtcNow.ToString("o") });
    }

    /// <summary>The ledger of a 2.6.2 to 2.6.4 node: the baseline's one row, no migration after it (2.7 adds 041 and 042).</summary>
    private static async Task MakeLedgerThatOfA262NodeAsync(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        await conn.ExecuteAsync("DROP TRIGGER IF EXISTS trg_migration_ledger_guard");
        await conn.ExecuteAsync("DELETE FROM tbl_migration WHERE version > @baseline", new { baseline = MigrationRunner.BaselineVersion });
    }

    private static async Task<int> MigrationVersionOfAsync(string snapshotPath)
    {
        await using var fs = File.OpenRead(snapshotPath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (await tar.GetNextEntryAsync() is { } entry)
            if (entry.Name == "manifest.json")
            {
                using var ms = new MemoryStream();
                await entry.DataStream!.CopyToAsync(ms);
                return JsonDocument.Parse(ms.ToArray()).RootElement.GetProperty("migrationVersion").GetInt32();
            }
        throw new InvalidOperationException("no manifest");
    }

    [Fact]
    public async Task A_snapshot_of_a_2_6_1_node_joins_a_2_6_2_node()
    {
        await MakeLedgerThatOfA261NodeAsync(_producerFactory);
        await InsertProducerFolderAndArticleAsync();
        var info = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 10);
        var path = _producerSnapshot.GetSnapshotPath(info.FileName);
        (await MigrationVersionOfAsync(path)).Should().Be(40, "a 2.6.1 node writes the number of its last migration");

        await _joinerSnapshot.RestoreForJoinAsync(path, await File.ReadAllBytesAsync($"{path}.sig"), _producerPubKey);

        using var conn = _joinerFactory.CreateConnection();
        (await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_article")).Should().Be(1);
        (await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_migration")).Should().Be(ExpectedMigrations.Count, "the joiner's own ledger is not replaced by the snapshot's");
    }

    [Fact]
    public async Task A_snapshot_of_a_2_6_2_node_joins_a_2_6_1_node()
    {
        await MakeLedgerThatOfA261NodeAsync(_joinerFactory);
        await MakeLedgerThatOfA262NodeAsync(_producerFactory);
        await InsertProducerFolderAndArticleAsync();
        var info = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 10);
        var path = _producerSnapshot.GetSnapshotPath(info.FileName);
        (await MigrationVersionOfAsync(path)).Should().Be(40, "the baseline is migration 40: a 2.6.1 node reads the number as its own");

        await _joinerSnapshot.RestoreForJoinAsync(path, await File.ReadAllBytesAsync($"{path}.sig"), _producerPubKey);

        using var conn = _joinerFactory.CreateConnection();
        (await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_article")).Should().Be(1);
        (await conn.QuerySingleAsync<int>("SELECT COUNT(*) FROM tbl_migration")).Should().Be(39, "the joiner's ledger is its own");
    }

    /// <summary>Release 2.7 added 041 and 042, release 2.7.5 043, the LAN sync release 044 and 045 and release 2.12 046, 047, 049 and 050, so their snapshots carry a newer schema: a node that stops at 40 (2.6.1 to 2.6.4) is told to upgrade first, as for any newer schema.</summary>
    [Fact]
    public async Task A_snapshot_of_a_2_7_node_is_refused_by_a_node_that_stops_at_schema_40()
    {
        await MakeLedgerThatOfA261NodeAsync(_joinerFactory);
        await InsertProducerFolderAndArticleAsync();
        var info = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 10);
        var path = _producerSnapshot.GetSnapshotPath(info.FileName);
        (await MigrationVersionOfAsync(path)).Should().Be(ExpectedMigrations.LatestVersion, "the snapshot carries the latest expected migration version");

        var act = async () => await _joinerSnapshot.RestoreForJoinAsync(path, await File.ReadAllBytesAsync($"{path}.sig"), _producerPubKey);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*schema version {ExpectedMigrations.LatestVersion}*this node is on version 40*Upgrade this node first*");
    }

    [Fact]
    public async Task A_snapshot_of_release_2_13_joins_with_its_folders_and_articles_as_they_stood()
    {
        List<string> folders, articles;
        using (var conn = _producerFactory.CreateConnection())
        {
            await conn.ExecuteAsync(PreHistoryBank.WithoutTheHistory + PreHistoryBank.TheLedgerToo);
            await PreHistoryBank.FillAsync(conn);
            folders = (await conn.QueryAsync<string>(PreHistoryBank.Folders)).ToList();
            articles = (await conn.QueryAsync<string>(PreHistoryBank.ArticlesBefore)).ToList();
        }

        await JoinProducerSnapshotAsync();

        for (var computed = 0; computed < 2; computed++)
        {
            using (var conn = _joinerFactory.CreateConnection())
            {
                (await conn.QueryAsync<string>(PreHistoryBank.Folders)).Should().Equal(folders);
                (await conn.QueryAsync<string>(PreHistoryBank.ArticlesAfter)).Should().Equal(articles);
            }
            await new FolderRepository(_joinerFactory, new CallerScopeHolder()).RebuildFoldersAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stand_in_above_a_mirror_does_not_join_as_a_folder(bool mirrorGone)
    {
        var team = await RenamedFolderOverAMirror.MakeAsync(_producerFactory, mirrorGone);

        await JoinProducerSnapshotAsync();

        RenamedFolderOverAMirror.IsAsItWas(_joinerFactory, team, mirrorGone);
    }

    private async Task JoinProducerSnapshotAsync()
    {
        var info = await _producerSnapshot.CreateAsync(filterSecrets: true, sign: true, cpSequenceNum: 10);
        var path = _producerSnapshot.GetSnapshotPath(info.FileName);
        await _joinerSnapshot.RestoreForJoinAsync(path, await File.ReadAllBytesAsync($"{path}.sig"), _producerPubKey);
    }

    private async Task<Guid> InsertProducerFolderAndArticleAsync()
    {
        using var conn = _producerFactory.CreateConnection();
        var folderId = Guid.NewGuid();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_folder (id, path, name, created_at, updated_at) VALUES (@Id, @Path, @Name, @CreatedAt, @UpdatedAt)",
            new { Id = folderId, Path = "/Test", Name = "Test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        var articleId = Guid.NewGuid();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, embedding_pending, created_at, updated_at) VALUES (@Id, @Title, @Path, @Status, @EmbeddingPending, @CreatedAt, @UpdatedAt)",
            new { Id = articleId, Title = "Test Article", Path = "/Test", Status = "A", EmbeddingPending = false, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });

        await conn.ExecuteAsync(
            "INSERT INTO tbl_blob (hash, data, size, created_at) VALUES (sha256(@Body), @Body, length(@Body), @Now); INSERT INTO tbl_article_body (article_id, ciphertext_hash, iv, encrypted_dek, dek_iv) VALUES (@Id, sha256(@Body), @Iv, @Dek, @DekIv)",
            new { Id = articleId, Body = new byte[] { 1, 2, 3 }, Iv = new byte[12], Dek = new byte[48], DekIv = new byte[12], Now = DateTime.UtcNow.ToString("o") });
        return articleId;
    }

    private async Task InsertProducerProjectionMatrixAsync()
    {
        using var conn = _producerFactory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_projection_matrix (encrypted_matrix, iv, created_at) VALUES (@Matrix, @Iv, @CreatedAt)",
            new { Matrix = new byte[64], Iv = new byte[12], CreatedAt = DateTime.UtcNow });
    }

    private static async Task ExtractTarGzToDirAsync(string tarGzPath, string destDir)
    {
        await using var fs = File.OpenRead(tarGzPath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);

        while (await tar.GetNextEntryAsync() is { } entry)
        {
            if (entry.EntryType != TarEntryType.RegularFile) continue;
            var destPath = Path.GetFullPath(Path.Combine(destDir, entry.Name));
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }
}
