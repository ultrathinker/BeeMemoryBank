using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Verifies that external-content FTS5 metadata indexes are checked and rebuilt when implicit
/// rowids of <c>tbl_article</c> or <c>tbl_folder</c> (both TEXT PRIMARY KEY tables) shift or swap
/// after a <c>VACUUM</c> / <c>VACUUM INTO</c>.
/// </summary>
public class Fts5VacuumVerificationTests
{
    private static async Task<DbConnectionFactory> CreatePlainAsync(string label)
    {
        var factory = DbConnectionFactory.CreateInMemory($"bmb_fts5vac_{label}_{Guid.NewGuid():N}");
        await new MigrationRunner(factory).RunMigrationsAsync();
        return factory;
    }

    [Fact]
    public async Task VerifyAndRebuild_CleanDatabase_ReturnsZero()
    {
        using var factory = await CreatePlainAsync("clean");
        using var conn = factory.CreateConnection();
        var now = DateTime.UtcNow.ToString("o");

        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 'Alpha guide', '/Alpha', 'A', @now, @now)",
            new { id = Guid.NewGuid().ToString("D"), now });
        await conn.ExecuteAsync(
            "INSERT INTO tbl_folder (id, path, name, parent_path, status, created_at, updated_at) VALUES (@id, '/Alpha', 'Alpha', '/', 'A', @now, @now)",
            new { id = Guid.NewGuid().ToString("D"), now });
        await conn.ExecuteAsync("INSERT INTO tbl_concept_tag (name) VALUES ('alpha')");

        (await Fts5IndexVerifier.VerifyAndRebuildAsync(conn)).Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAndRebuild_DetectsShiftedArticleAndFolderRowids_AndRebuilds()
    {
        using var factory = await CreatePlainAsync("shift");
        using var conn = factory.CreateConnection();
        var now = DateTime.UtcNow.ToString("o");
        var articleId = Guid.NewGuid().ToString("D");
        var folderId = Guid.NewGuid().ToString("D");

        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 'Quantum runbook', '/Ops', 'A', @now, @now)",
            new { id = articleId, now });
        await conn.ExecuteAsync(
            "INSERT INTO tbl_folder (id, path, name, parent_path, status, created_at, updated_at) VALUES (@id, '/Ops', 'Operations', '/', 'A', @now, @now)",
            new { id = folderId, now });

        // Simulate SQLite renumbering rowids during VACUUM on TEXT PRIMARY KEY tables by dropping
        // the FTS sync triggers, moving the rows to higher rowids, then restoring the triggers.
        var artTriggerAi = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ai'");
        var artTriggerAd = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ad'");
        var folTriggerAi = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_folder_ai'");
        var folTriggerAd = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_folder_ad'");

        await conn.ExecuteAsync("DROP TRIGGER trg_fts_article_ai; DROP TRIGGER trg_fts_article_ad; DROP TRIGGER trg_fts_folder_ai; DROP TRIGGER trg_fts_folder_ad;");
        await conn.ExecuteAsync("UPDATE tbl_article SET rowid = rowid + 100 WHERE id = @articleId", new { articleId });
        await conn.ExecuteAsync("UPDATE tbl_folder SET rowid = rowid + 200 WHERE id = @folderId", new { folderId });
        await conn.ExecuteAsync(artTriggerAi);
        await conn.ExecuteAsync(artTriggerAd);
        await conn.ExecuteAsync(folTriggerAi);
        await conn.ExecuteAsync(folTriggerAd);

        // Before repair: JOIN on rowid misses both rows completely!
        (await conn.QueryAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'quantum'"))
            .Should().BeEmpty("shifted rowid breaks external-content FTS5 join");
        (await conn.QueryAsync<string>(
            "SELECT d.id FROM fts_folder f JOIN tbl_folder d ON d.rowid = f.rowid WHERE fts_folder MATCH 'operations'"))
            .Should().BeEmpty("shifted rowid breaks external-content FTS5 join");

        // Verifier must detect both drifted indexes and rebuild them.
        var rebuilt = Fts5IndexVerifier.VerifyAndRebuild(conn);
        rebuilt.Should().BeEquivalentTo(["fts_article", "fts_folder"]);

        // After repair: both JOIN queries return the exact rows again.
        (await conn.QueryAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'quantum'"))
            .Should().Equal(articleId);
        (await conn.QueryAsync<string>(
            "SELECT d.id FROM fts_folder f JOIN tbl_folder d ON d.rowid = f.rowid WHERE fts_folder MATCH 'operations'"))
            .Should().Equal(folderId);

        // Running again is clean.
        Fts5IndexVerifier.VerifyAndRebuild(conn).Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAndRebuild_DetectsSwappedArticleRowids_AndRebuilds()
    {
        using var factory = await CreatePlainAsync("swap");
        using var conn = factory.CreateConnection();
        var now = DateTime.UtcNow.ToString("o");
        var idA = Guid.NewGuid().ToString("D");
        var idB = Guid.NewGuid().ToString("D");

        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 'First cedar', '/A', 'A', @now, @now)",
            new { id = idA, now });
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 'Second maple', '/B', 'A', @now, @now)",
            new { id = idB, now });

        var rowA = await conn.QuerySingleAsync<long>("SELECT rowid FROM tbl_article WHERE id = @idA", new { idA });
        var rowB = await conn.QuerySingleAsync<long>("SELECT rowid FROM tbl_article WHERE id = @idB", new { idB });
        var auSql = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_au'");

        // Swap rowids without changing the set of docsize keys — only integrity-check catches this.
        await conn.ExecuteAsync("DROP TRIGGER trg_fts_article_au");
        await conn.ExecuteAsync("UPDATE tbl_article SET title = 'Second maple' WHERE rowid = @rowA", new { rowA });
        await conn.ExecuteAsync("UPDATE tbl_article SET title = 'First cedar' WHERE rowid = @rowB", new { rowB });
        await conn.ExecuteAsync(auSql);

        // Before repair: searching 'cedar' returns the wrong article (idA instead of idB)!
        (await conn.QuerySingleAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'cedar'"))
            .Should().Be(idA);

        Fts5IndexVerifier.VerifyAndRebuild(conn).Should().Equal("fts_article");

        (await conn.QuerySingleAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'cedar'"))
            .Should().Be(idB);
        (await conn.QuerySingleAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'maple'"))
            .Should().Be(idA);
    }

    [Fact]
    public async Task Vacuum_And_VacuumInto_PreserveSearchConsistency_PlainAndSealed()
    {
        foreach (var sealedDb in new[] { false, true })
        {
            using var factory = sealedDb
                ? DbConnectionFactory.CreateSealedForTests($"fts5vac_s_{Guid.NewGuid():N}")
                : DbConnectionFactory.CreateInMemory($"fts5vac_p_{Guid.NewGuid():N}");
            await new MigrationRunner(factory).RunMigrationsAsync();

            var ids = new List<(string Id, string Token)>();
            using (var conn = factory.CreateConnection())
            {
                var now = DateTime.UtcNow.ToString("o");
                for (var i = 0; i < 40; i++)
                {
                    var id = Guid.NewGuid().ToString("D");
                    var token = $"token{i:D3}z";
                    await conn.ExecuteAsync(
                        "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, @t, '/Vac', 'A', @now, @now)",
                        new { id, t = $"Article {token}", now });
                    ids.Add((id, token));
                }

                // Delete every other row so VACUUM actually compacts and rearranges pages.
                for (var i = 0; i < ids.Count; i += 2)
                    await conn.ExecuteAsync("DELETE FROM tbl_article WHERE id = @id", new { id = ids[i].Id });

                await conn.ExecuteAsync("VACUUM");
                await Fts5IndexVerifier.VerifyAndRebuildAsync(conn);

                // Every surviving article must still resolve to itself via FTS5 JOIN.
                for (var i = 1; i < ids.Count; i += 2)
                {
                    var hit = await conn.QuerySingleOrDefaultAsync<string>(
                        "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH @tok",
                        new { tok = ids[i].Token });
                    hit.Should().Be(ids[i].Id, $"article {ids[i].Token} must stay indexed after VACUUM (sealed={sealedDb})");
                }

                // Note: current SQLite keeps rowids on indexed tables across VACUUM; this test
                // verifies the verifier does not break search on plain or sealed copies. Actual
                // drift detection and rebuild are proven by the shift/swap tests above and below.
                var targetPath = Path.Combine(Path.GetTempPath(), $"bmb_fts5_vacinto_{Guid.NewGuid():N}.db");
                await conn.ExecuteAsync($"VACUUM INTO '{targetPath.Replace("'", "''")}'");

                using var target = factory.OpenFile(targetPath);
                await Fts5IndexVerifier.VerifyAndRebuildAsync(target);
                for (var i = 1; i < ids.Count; i += 2)
                {
                    var hit = await target.QuerySingleOrDefaultAsync<string>(
                        "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH @tok",
                        new { tok = ids[i].Token });
                    hit.Should().Be(ids[i].Id, $"article {ids[i].Token} must stay indexed after VACUUM INTO (sealed={sealedDb})");
                }
            }
        }
    }

    [Fact]
    public async Task VacuumInto_WithDriftedRowid_IsDetectedAndRepaired()
    {
        using var factory = await CreatePlainAsync("vacdrift");
        var articleId = Guid.NewGuid().ToString("D");
        var targetPath = Path.Combine(Path.GetTempPath(), $"bmb_fts5_vacdrift_{Guid.NewGuid():N}.db");

        using (var conn = factory.CreateConnection())
        {
            var now = DateTime.UtcNow.ToString("o");
            await conn.ExecuteAsync(
                "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, 'Helios playbook', '/Ops', 'A', @now, @now)",
                new { id = articleId, now });

            var aiSql = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ai'");
            var adSql = await conn.QuerySingleAsync<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ad'");
            await conn.ExecuteAsync("DROP TRIGGER trg_fts_article_ai; DROP TRIGGER trg_fts_article_ad;");
            await conn.ExecuteAsync("UPDATE tbl_article SET rowid = rowid + 50 WHERE id = @articleId", new { articleId });
            await conn.ExecuteAsync(aiSql);
            await conn.ExecuteAsync(adSql);

            await conn.ExecuteAsync($"VACUUM INTO '{targetPath.Replace("'", "''")}'");
        }

        using var target = factory.OpenFile(targetPath);
        (await target.QueryAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'helios'"))
            .Should().BeEmpty("the shifted rowid survives VACUUM INTO until the verifier rebuilds FTS5");

        (await Fts5IndexVerifier.VerifyAndRebuildAsync(target)).Should().Equal("fts_article");

        (await target.QueryAsync<string>(
            "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'helios'"))
            .Should().Equal(articleId);
    }
}
