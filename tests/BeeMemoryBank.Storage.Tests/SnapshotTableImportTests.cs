using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// The restore/join importer must copy tables by column NAME. Before this helper existed every
/// restore path ran <c>INSERT INTO t SELECT * FROM snap.t</c>, which is positional — and once
/// migration 017 dropped the inline ciphertext column, a snapshot from an older schema would
/// either fail on column count (016 snapshot) or, with the SAME count (pre-016 snapshot),
/// silently write ciphertext into iv, iv into encrypted_dek and dek_iv into ciphertext_hash.
/// Each case here builds a snapshot database in the old shape and imports it into a current one.
/// </summary>
public class SnapshotTableImportTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private string _snapPath = null!;

    private static readonly byte[] Body = [10, 20, 30, 40];
    private static readonly byte[] Iv = [1, 2, 3];
    private static readonly byte[] Dek = [4, 5, 6];
    private static readonly byte[] DekIv = [7, 8, 9];
    private static readonly string ArticleId = Guid.NewGuid().ToString();

    public async Task InitializeAsync()
    {
        _factory = DbConnectionFactory.CreateInMemory($"bmb_snapimport_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
        _snapPath = Path.Combine(Path.GetTempPath(), $"bmb_snap_{Guid.NewGuid():N}.db");
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        try { File.Delete(_snapPath); } catch { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ImportedArticles_DoNotCarryTheSourceNodesSearchFlags()
    {
        await BuildSnapshotAsync(
            "CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT, status TEXT, created_at TEXT, updated_at TEXT, index_pending INTEGER, embedding_pending INTEGER)",
            "INSERT INTO tbl_article VALUES (@id, 'indexed elsewhere', '/', 'A', 'now', 'now', 0, 0)");

        using var conn = (SqliteConnection)_factory.CreateConnection();
        await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
        using (var tx = conn.BeginTransaction())
        {
            SnapshotTableImport.CopyTable(conn, tx, "tbl_article", orIgnore: false);
            tx.Commit();
        }
        await conn.ExecuteAsync("DETACH DATABASE snap");

        var flags = await conn.QuerySingleAsync<(long Index, long Embedding)>("SELECT index_pending, embedding_pending FROM tbl_article");
        flags.Should().Be((1L, 1L), "what another node indexed or embedded says nothing about this one");
    }

    [Fact]
    public async Task Pre016Snapshot_SameColumnCount_ImportsByNameAndAdoptsInlineCiphertext()
    {
        // Pre-016 shape: 5 columns, ciphertext inline, no hash column, no tbl_blob at all.
        await BuildSnapshotAsync(
            "CREATE TABLE tbl_article_body (article_id TEXT PRIMARY KEY, ciphertext BLOB NOT NULL, iv BLOB NOT NULL, encrypted_dek BLOB NOT NULL, dek_iv BLOB NOT NULL)",
            "INSERT INTO tbl_article_body VALUES (@id, @body, @iv, @dek, @dekIv)");

        await ImportAsync();

        using var conn = _factory.CreateConnection();
        var row = await conn.QuerySingleAsync(
            "SELECT b.iv AS Iv, b.encrypted_dek AS Dek, b.dek_iv AS DekIv, b.ciphertext_hash AS Hash, bl.data AS Data " +
            "FROM tbl_article_body b LEFT JOIN tbl_blob bl ON bl.hash = b.ciphertext_hash WHERE b.article_id = @id",
            new { id = ArticleId });
        ((byte[])row.Iv).Should().Equal(Iv, "positional import would have put the ciphertext here");
        ((byte[])row.Dek).Should().Equal(Dek);
        ((byte[])row.DekIv).Should().Equal(DekIv);
        ((string)row.Hash).Should().Be(BlobHash.Compute(Body));
        ((byte[])row.Data).Should().Equal(Body, "the inline bytes must have been folded into tbl_blob");
    }

    [Fact]
    public async Task Migration016Snapshot_ExtraColumn_ImportsWithoutCountMismatch()
    {
        // 016 shape: hash column present AND inline ciphertext still there (6 columns).
        var hash = BlobHash.Compute(Body);
        await BuildSnapshotAsync(
            "CREATE TABLE tbl_article_body (article_id TEXT PRIMARY KEY, ciphertext BLOB NOT NULL, iv BLOB NOT NULL, encrypted_dek BLOB NOT NULL, dek_iv BLOB NOT NULL, ciphertext_hash TEXT); " +
            "CREATE TABLE tbl_blob (hash TEXT PRIMARY KEY, data BLOB NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL)",
            "INSERT INTO tbl_article_body VALUES (@id, @body, @iv, @dek, @dekIv, @hash); " +
            "INSERT INTO tbl_blob VALUES (@hash, @body, length(@body), 'now')",
            hash);

        await ImportAsync(includeBlobTable: true);

        using var conn = _factory.CreateConnection();
        var data = await conn.QuerySingleAsync<byte[]>(
            "SELECT bl.data FROM tbl_article_body b JOIN tbl_blob bl ON bl.hash = b.ciphertext_hash WHERE b.article_id = @id",
            new { id = ArticleId });
        data.Should().Equal(Body);
    }

    // tbl_media.uploaded_by is a node-local owner key ("u{userId}"); user ids are per-node, so
    // carrying it across would let a different person on the importing node pass the uploader
    // check for someone else's unlinked file.
    [Fact]
    public async Task MediaUploadedBy_IsNotCarriedAcrossBySnapshotImport()
    {
        string createSql;
        using (var live = _factory.CreateConnection())
            createSql = await live.QuerySingleAsync<string>(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'tbl_media'");
        var mediaId = Guid.NewGuid().ToString();
        // The copied DDL keeps its FK to tbl_article, which this bare snapshot doesn't have.
        using (var snap = new SqliteConnection($"Data Source={_snapPath};Foreign Keys=False"))
        {
            snap.Open();
            await snap.ExecuteAsync(createSql);
            await snap.ExecuteAsync(
                @"INSERT INTO tbl_media (id, article_id, file_name, content_type, file_size, encrypted_dek, dek_iv, iv,
                                         status, lamport_ts, created_at, kind, uploaded_by)
                  VALUES (@id, NULL, 'pending.txt', 'text/plain', 3, @dek, @dekIv, @iv, 'A', 1, 'now', 'attachment', 'u1')",
                new { id = mediaId, dek = Dek, dekIv = DekIv, iv = Iv });
        }

        using var conn = (SqliteConnection)_factory.CreateConnection();
        await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
        using (var tx = conn.BeginTransaction())
        {
            var copied = SnapshotTableImport.CopyTable(conn, tx, "tbl_media", orIgnore: true);
            copied.Should().NotContain("uploaded_by");
            tx.Commit();
        }

        var row = await conn.QuerySingleAsync(
            "SELECT file_name AS FileName, uploaded_by AS UploadedBy FROM tbl_media WHERE id = @id", new { id = mediaId });
        ((string)row.FileName).Should().Be("pending.txt", "the rest of the row still imports");
        ((string?)row.UploadedBy).Should().BeNull();
    }

    // The same column marks an attachment that waits for its article. The mark names an article, not a user: without it
    // the attachment is never linked, and the orphan clean-up removes it.
    [Theory]
    [InlineData("awaiting-create")]
    [InlineData("awaiting-link")]
    public async Task AWaitingAttachment_KeepsItsMarkThroughImport_AndStartsItsWaitAgain(string kind)
    {
        string createSql;
        using (var live = _factory.CreateConnection())
            createSql = await live.QuerySingleAsync<string>(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'tbl_media'");
        var waiting = Guid.NewGuid().ToString();
        var ofAgent = Guid.NewGuid().ToString();
        var mark = $"{kind}:{Guid.NewGuid()}";
        const string longAgo = "2020-01-01T00:00:00.0000000Z";
        using (var snap = new SqliteConnection($"Data Source={_snapPath};Foreign Keys=False"))
        {
            snap.Open();
            await snap.ExecuteAsync(createSql);
            foreach (var (id, uploadedBy) in new[] { (waiting, mark), (ofAgent, "a5") })
                await snap.ExecuteAsync(
                    @"INSERT INTO tbl_media (id, article_id, file_name, content_type, file_size, encrypted_dek, dek_iv, iv,
                                             status, lamport_ts, created_at, kind, uploaded_by)
                      VALUES (@id, NULL, 'f.txt', 'text/plain', 3, @dek, @dekIv, @iv, 'A', 1, @longAgo, 'attachment', @uploadedBy)",
                    new { id, uploadedBy, longAgo, dek = Dek, dekIv = DekIv, iv = Iv });
        }
        var before = DateTime.UtcNow;

        using var conn = (SqliteConnection)_factory.CreateConnection();
        await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
        using (var tx = conn.BeginTransaction())
        {
            SnapshotTableImport.CopyTable(conn, tx, "tbl_media", orIgnore: true);
            tx.Commit();
        }

        var rows = (await conn.QueryAsync<(string Id, string? UploadedBy, string CreatedAt)>(
            "SELECT id, uploaded_by, created_at FROM tbl_media")).ToDictionary(r => r.Id);
        rows[waiting].UploadedBy.Should().Be(mark);
        DateTime.Parse(rows[waiting].CreatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind)
            .Should().BeOnOrAfter(before, "the clean-up of this node counts the wait from the import, not from the other node's receipt");
        rows[ofAgent].UploadedBy.Should().BeNull("an owner key means somebody else here");
        rows[ofAgent].CreatedAt.Should().Be(longAgo);
    }

    // The snapshot has the article and the row still waits for it: whichever table comes first, the import links them.
    [Theory]
    [InlineData("tbl_article", "tbl_media")]
    [InlineData("tbl_media", "tbl_article")]
    public async Task AWaitingAttachmentWhoseArticleTheSnapshotHas_IsLinkedByTheImport(string first, string second)
    {
        var article = Guid.NewGuid();
        var media = await BuildWaitingSnapshotAsync(article, withArticle: true);

        using var conn = (SqliteConnection)_factory.CreateConnection();
        await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
        using (var tx = conn.BeginTransaction())
        {
            SnapshotTableImport.CopyTable(conn, tx, first, orIgnore: true);
            SnapshotTableImport.CopyTable(conn, tx, second, orIgnore: true);
            tx.Commit();
        }

        var linkedTo = await conn.ExecuteScalarAsync<string?>("SELECT article_id FROM tbl_media WHERE id = @media", new { media });
        linkedTo.Should().NotBeNull();
        Guid.Parse(linkedTo!).Should().Be(article);
    }

    [Fact]
    public async Task AnImportedWait_IsCountedByTheCleanUpLikeAnyOtherRow()
    {
        var media = await BuildWaitingSnapshotAsync(Guid.NewGuid(), withArticle: false);

        using (var conn = (SqliteConnection)_factory.CreateConnection())
        {
            await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
            using var tx = conn.BeginTransaction();
            SnapshotTableImport.CopyTable(conn, tx, "tbl_media", orIgnore: true);
            tx.Commit();
        }

        var repository = new MediaRepository(_factory, new CallerScopeHolder());
        (await repository.GetOrphanedOlderThanAsync(DateTime.UtcNow.AddSeconds(5))).Should()
            .ContainSingle("a wait that started now is over five seconds later").Which.Id.Should().Be(media);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    /// <summary>A snapshot with one attachment waiting for <paramref name="article"/>, and that article when asked.</summary>
    private async Task<Guid> BuildWaitingSnapshotAsync(Guid article, bool withArticle)
    {
        DapperConfig.Configure();
        List<string> ddl;
        using (var live = _factory.CreateConnection())
            ddl = (await live.QueryAsync<string>(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name IN ('tbl_article', 'tbl_media')")).ToList();
        var media = Guid.NewGuid();
        using var snap = new SqliteConnection($"Data Source={_snapPath};Foreign Keys=False");
        snap.Open();
        foreach (var sql in ddl) await snap.ExecuteAsync(sql);
        var now = DateTime.UtcNow;
        if (withArticle)
            await snap.ExecuteAsync(
                "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@article, 't', '/', 'A', @now, @now)",
                new { article, now });
        await snap.ExecuteAsync(
            @"INSERT INTO tbl_media (id, article_id, file_name, content_type, file_size, encrypted_dek, dek_iv, iv,
                                     status, lamport_ts, created_at, kind, uploaded_by)
              VALUES (@media, NULL, 'f.txt', 'text/plain', 3, @dek, @dekIv, @iv, 'A', 1, @now, 'attachment', @mark)",
            new { media, mark = BeeMemoryBank.Core.Models.Media.AwaitingByCreate(article), now, dek = Dek, dekIv = DekIv, iv = Iv });
        return media;
    }


    private async Task BuildSnapshotAsync(string schema, string insert, string? hash = null)
    {
        using var snap = new SqliteConnection($"Data Source={_snapPath}");
        snap.Open();
        await snap.ExecuteAsync(schema);
        await snap.ExecuteAsync(insert, new { id = ArticleId, body = Body, iv = Iv, dek = Dek, dekIv = DekIv, hash });
    }

    private async Task ImportAsync(bool includeBlobTable = false)
    {
        using var conn = (SqliteConnection)_factory.CreateConnection();
        await conn.ExecuteAsync("PRAGMA foreign_keys = OFF");
        await conn.ExecuteAsync($"ATTACH DATABASE '{_snapPath.Replace("'", "''")}' AS snap");
        // The FK to tbl_article is irrelevant here; the article row is not what is under test.
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 't', '/', 'A', 'now', 'now')",
            new { id = ArticleId });
        using var tx = conn.BeginTransaction();
        if (includeBlobTable) SnapshotTableImport.CopyTable(conn, tx, "tbl_blob", orIgnore: true);
        SnapshotTableImport.CopyTable(conn, tx, "tbl_article_body", orIgnore: true);
        SnapshotTableImport.AdoptLegacyInlineCiphertext(conn, tx);
        tx.Commit();
    }
}
