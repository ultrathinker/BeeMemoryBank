using BeeMemoryBank.Rekey;
using BeeMemoryBank.Rekey.Steps;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Rekey.Tests;

public sealed class Fts5ScrubDriftTests
{
    /// <summary>
    /// Verifies that a database with drifted FTS5 rowids completes <see cref="RekeyRunner.ScrubAsync"/>
    /// and returns the expected article via a JOIN search afterwards.
    ///
    /// Note: on SQLite3MC 3.53.4 with this page layout, <c>rebuild</c> left <c>freelist_count == 0</c>,
    /// so this test does NOT catch a regression that moves the <c>freelist_count</c> check back after
    /// <c>VerifyAndRebuildAsync</c> (whereas on Python sqlite3 3.51.2 <c>rebuild</c> leaves 3 free pages).
    /// </summary>
    [Fact]
    public async Task ScrubAsync_WithDriftedRowids_SucceedsAndRepairsSearch()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bmb_rekeydrift_{Guid.NewGuid():N}.db");
        using var factory = new DbConnectionFactory(path);
        await new MigrationRunner(factory).RunMigrationsAsync();

        using (var conn = (SqliteConnection)factory.CreateConnection())
        {
            var now = DateTime.UtcNow.ToString("o");
            // Commit in batches so FTS5 builds multiple segments; rebuild then consolidates them
            // and leaves freed shadow-table pages on the freelist (even with secure_delete=ON).
            for (var i = 0; i < 300; i += 20)
            {
                using var tx = conn.BeginTransaction();
                for (var j = i; j < i + 20; j++)
                {
                    conn.Execute(
                        "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, @title, '/Ops', 'A', @now, @now)",
                        new { id = $"rk-{j:D4}", title = $"Rekey drift beta{j:D4} bucket{j % 13}", now }, tx);
                }
                tx.Commit();
            }

            var aiSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ai'");
            var adSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ad'");
            await conn.ExecuteAsync("DROP TRIGGER trg_fts_article_ai; DROP TRIGGER trg_fts_article_ad;");
            await conn.ExecuteAsync("UPDATE tbl_article SET rowid = rowid + 500");
            await conn.ExecuteAsync(aiSql);
            await conn.ExecuteAsync(adSql);

            await RekeyRunner.ScrubAsync(conn, path, keyed: false);

            var hit = (await conn.QueryAsync<string>(
                "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'beta0042'")).ToList();
            hit.Should().Equal("rk-0042");
        }
    }

    [Fact]
    public async Task RowResealGuard_EveryBlobHashColumnExceptBaselineIsCovered()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bmb_resealguard_{Guid.NewGuid():N}.db");
        using var factory = new DbConnectionFactory(path);
        await new MigrationRunner(factory).RunMigrationsAsync();

        using var conn = factory.CreateConnection();
        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'fts_%' AND name <> 'tbl_blob'"))
            .ToList();

        var referencedTables = System.Text.RegularExpressions.Regex.Matches(
                RowResealStep.ReferencedBlobs, @"\bFROM\s+\[?([A-Za-z0-9_]+)\]?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var uncovered = new List<string>();
        foreach (var table in tables)
        {
            // tbl_baseline_blob is cleared by EventLogResetStep during offline re-key.
            if (table.Equals("tbl_baseline_blob", StringComparison.OrdinalIgnoreCase)) continue;

            var safe = table.Replace("'", "''");
            var cols = await conn.QueryAsync<(long Cid, string Name)>(
                $"SELECT cid, name FROM pragma_table_info('{safe}')");
            foreach (var (_, col) in cols)
            {
                if (col.Equals("ciphertext_hash", StringComparison.OrdinalIgnoreCase)
                    || col.Equals("ciphertext_sha256", StringComparison.OrdinalIgnoreCase)
                    || col.Equals("hash", StringComparison.OrdinalIgnoreCase))
                {
                    if (!referencedTables.Contains(table))
                        uncovered.Add($"{table}.{col}");
                }
            }

            var fks = await conn.QueryAsync<(long Id, long Seq, string TargetTable, string FromCol)>(
                $"SELECT id, seq, \"table\", \"from\" FROM pragma_foreign_key_list('{safe}')");
            foreach (var fk in fks)
            {
                if (fk.TargetTable.Equals("tbl_blob", StringComparison.OrdinalIgnoreCase)
                    && !referencedTables.Contains(table))
                {
                    uncovered.Add($"{table}.{fk.FromCol}");
                }
            }
        }

        uncovered.Should().BeEmpty(
            "every table referencing tbl_blob (except tbl_baseline_blob, which EventLogResetStep clears) must be listed in RowResealStep.ReferencedBlobs");
    }
}
