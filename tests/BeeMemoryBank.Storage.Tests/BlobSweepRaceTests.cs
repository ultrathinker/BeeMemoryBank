using System.Security.Cryptography;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Race and scale guarantees for <see cref="BlobRepository.SweepUnreferencedAsync"/>:
/// - candidates are scanned outside the write lock,
/// - a blob referenced between the scan and BEGIN IMMEDIATE (including via an event or a
///   snapshot-style import of an old-dated blob) is never deleted,
/// - >50,000 orphans sweep cleanly in chunks without hitting SQLite's bound-parameter limit.
/// </summary>
public class BlobSweepRaceTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private BlobRepository _repo = null!;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_blobrace_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
        _repo = new BlobRepository(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Sweep_NoOrphans_DoesNotAcquireWriteLock()
    {
        var hookCalled = false;
        _repo.BeforeWriteLock = () => hookCalled = true;

        var fresh = await _repo.StoreAsync([1, 2, 3]);
        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));

        swept.Should().Be(0);
        hookCalled.Should().BeFalse("when there are no candidate orphans the sweep must not take the write lock");
        (await _repo.GetAsync(fresh)).Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_DoesNotDeleteBlobReferencedByArticleBodyBetweenScanAndWriteLock()
    {
        var candidate = await OldBlobAsync();
        var articleId = await InsertArticleAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            conn.Execute(
                @"INSERT INTO tbl_article_body (article_id, ciphertext_hash, iv, encrypted_dek, dek_iv)
                  VALUES (@articleId, @candidate, X'00', X'00', X'00')",
                new { articleId, candidate });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(0);
        (await _repo.GetAsync(candidate)).Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_DoesNotDeleteBlobReferencedByArticleVersionBetweenScanAndWriteLock()
    {
        var candidate = await OldBlobAsync();
        var articleId = await InsertArticleAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            conn.Execute(
                @"INSERT INTO tbl_article_version (id, article_id, version_number, title, tree_path, ciphertext_hash, iv, encrypted_dek, dek_iv, created_at)
                  VALUES (@id, @articleId, 1, 't', '/', @candidate, X'00', X'00', X'00', @now)",
                new { id = Guid.NewGuid().ToString("D"), articleId, candidate, now = DateTime.UtcNow.ToString("o") });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(0);
        (await _repo.GetAsync(candidate)).Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_DoesNotDeleteBlobReferencedByMediaBetweenScanAndWriteLock()
    {
        var candidate = await OldBlobAsync();
        var articleId = await InsertArticleAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            conn.Execute(
                @"INSERT INTO tbl_media (id, article_id, file_name, content_type, file_size, encrypted_dek, dek_iv, iv, status, created_at, ciphertext_sha256)
                  VALUES (@id, @articleId, 'pic.png', 'image/png', 10, X'00', X'00', X'00', 'A', @now, @candidate)",
                new { id = Guid.NewGuid().ToString("D"), articleId, now = DateTime.UtcNow.ToString("o"), candidate });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(0);
        (await _repo.GetAsync(candidate)).Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_DoesNotDeleteBlobReferencedByBaselineBetweenScanAndWriteLock()
    {
        var candidate = await OldBlobAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            conn.Execute(
                "INSERT INTO tbl_baseline_blob (baseline_id, hash) VALUES (@id, @candidate)",
                new { id = Guid.NewGuid().ToString("D"), candidate });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(0);
        (await _repo.GetAsync(candidate)).Should().NotBeNull();
    }

    [Fact]
    public async Task Sweep_DoesNotDeleteBlobReferencedByEventOrSealedEventBetweenScanAndWriteLock()
    {
        var plainRef = await OldBlobAsync();
        var sealedRef = await OldBlobAsync();
        var trulyOrphan = await OldBlobAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            var now = DateTime.UtcNow.ToString("o");
            var node = Guid.NewGuid().ToString("D");
            conn.Execute(
                @"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at)
                  VALUES (@id, @node, 1, 'article_create', @payload, X'00', 2, @now)",
                new { id = Guid.NewGuid().ToString("D"), node, payload = $$"""{"ciphertext_sha256":"{{plainRef}}"}""", now });
            conn.Execute(
                @"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at)
                  VALUES (@id, @node, 2, 'sealed', @payload, X'00', 4, @now)",
                new { id = Guid.NewGuid().ToString("D"), node, payload = $$"""{"v":1,"b":["{{sealedRef}}"],"c":"AAAA"}""", now });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(1, "only the unreferenced orphan should be swept");
        (await _repo.GetAsync(plainRef)).Should().NotBeNull("late event reference must protect old blob");
        (await _repo.GetAsync(sealedRef)).Should().NotBeNull("late sealed event reference must protect old blob");
        (await _repo.GetAsync(trulyOrphan)).Should().BeNull();
    }

    [Fact]
    public async Task Sweep_RefreshesCreatedAtBetweenScanAndWriteLock_KeepsBlob()
    {
        var candidate = await OldBlobAsync();
        var trulyOrphan = await OldBlobAsync();

        _repo.BeforeWriteLock = () =>
        {
            using var conn = _factory.CreateConnection();
            conn.Execute("UPDATE tbl_blob SET created_at = @now WHERE hash = @candidate",
                new { now = DateTime.UtcNow.ToString("o"), candidate });
        };

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(1);
        (await _repo.GetAsync(candidate)).Should().NotBeNull("refreshed created_at restarts the grace period");
        (await _repo.GetAsync(trulyOrphan)).Should().BeNull();
    }

    [Fact]
    public async Task Sweep_MoreThan50000Orphans_SweepsAllWithoutParameterLimitError()
    {
        const int orphanCount = 50_100;
        var oldTime = DateTime.UtcNow.AddHours(-5).ToString("o");
        var keepBytes = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD };
        var keepHash = BlobHash.Compute(keepBytes);

        using (var conn = _factory.CreateConnection())
        using (var tx = conn.BeginTransaction())
        {
            conn.Execute(
                "INSERT INTO tbl_blob (hash, data, size, created_at) VALUES (@h, @d, @s, @t)",
                new { h = keepHash, d = keepBytes, s = keepBytes.LongLength, t = oldTime }, tx);

            var articleId = Guid.NewGuid().ToString("D");
            conn.Execute(
                @"INSERT INTO tbl_article (id, title, tree_path, status, lamport_ts, created_at, updated_at)
                  VALUES (@id, 'keep', '/', 'A', 1, @now, @now)",
                new { id = articleId, now = DateTime.UtcNow.ToString("o") }, tx);
            conn.Execute(
                @"INSERT INTO tbl_article_body (article_id, ciphertext_hash, iv, encrypted_dek, dek_iv)
                  VALUES (@articleId, @h, X'00', X'00', X'00')",
                new { articleId, h = keepHash }, tx);

            using var cmd = (Microsoft.Data.Sqlite.SqliteCommand)conn.CreateCommand();
            cmd.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)tx;
            cmd.CommandText = "INSERT INTO tbl_blob (hash, data, size, created_at) VALUES ($h, $d, $s, $t)";
            var pH = cmd.Parameters.Add("$h", Microsoft.Data.Sqlite.SqliteType.Text);
            var pD = cmd.Parameters.Add("$d", Microsoft.Data.Sqlite.SqliteType.Blob);
            var pS = cmd.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pT = cmd.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);
            var payload = new byte[4];
            pD.Value = payload;
            pS.Value = 4L;
            pT.Value = oldTime;

            for (var i = 0; i < orphanCount; i++)
            {
                // Deterministic distinct 64-hex hash avoiding keepHash.
                pH.Value = i.ToString("x64");
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        var swept = await _repo.SweepUnreferencedAsync(DateTime.UtcNow.AddHours(-2));
        swept.Should().Be(orphanCount);
        (await _repo.GetStatsAsync()).Count.Should().Be(1);
        (await _repo.GetAsync(keepHash)).Should().Equal(keepBytes);
    }

    [Fact]
    public async Task BlobSweepGuard_EveryBlobHashColumnInSchemaIsCovered()
    {
        var covered = BlobRepository.ReferencedColumns
            .Select(r => $"{r.Table}.{r.Column}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var conn = _factory.CreateConnection();
        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'fts_%' AND name <> 'tbl_blob'"))
            .ToList();

        var uncovered = new List<string>();
        foreach (var table in tables)
        {
            var safe = table.Replace("'", "''");
            var cols = await conn.QueryAsync<(long Cid, string Name)>(
                $"SELECT cid, name FROM pragma_table_info('{safe}')");
            foreach (var (_, col) in cols)
            {
                if (col.Equals("ciphertext_hash", StringComparison.OrdinalIgnoreCase)
                    || col.Equals("ciphertext_sha256", StringComparison.OrdinalIgnoreCase)
                    || col.Equals("hash", StringComparison.OrdinalIgnoreCase))
                {
                    var key = $"{table}.{col}";
                    if (!covered.Contains(key))
                        uncovered.Add(key);
                }
            }

            var fks = await conn.QueryAsync<(long Id, long Seq, string TargetTable, string FromCol)>(
                $"SELECT id, seq, \"table\", \"from\" FROM pragma_foreign_key_list('{safe}')");
            foreach (var fk in fks)
            {
                if (fk.TargetTable.Equals("tbl_blob", StringComparison.OrdinalIgnoreCase))
                {
                    var key = $"{table}.{fk.FromCol}";
                    if (!covered.Contains(key))
                        uncovered.Add(key);
                }
            }
        }

        uncovered.Should().BeEmpty(
            "every table column referencing tbl_blob must be listed in BlobRepository.ReferencedColumns so both sweep phases protect it");
    }

    private async Task<string> OldBlobAsync()
    {
        var hash = await _repo.StoreAsync(RandomNumberGenerator.GetBytes(32));
        using var conn = _factory.CreateConnection();
        await conn.ExecuteAsync("UPDATE tbl_blob SET created_at = @t WHERE hash = @hash",
            new { t = DateTime.UtcNow.AddHours(-5).ToString("o"), hash });
        return hash;
    }

    private async Task<string> InsertArticleAsync()
    {
        var articleId = Guid.NewGuid().ToString("D");
        using var conn = _factory.CreateConnection();
        var now = DateTime.UtcNow.ToString("o");
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_article (id, title, tree_path, status, lamport_ts, created_at, updated_at)
              VALUES (@id, 't', '/', 'A', 1, @now, @now)", new { id = articleId, now });
        return articleId;
    }
}
