using BeeMemoryBank.Vault.Sealed;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Core.Tests.Sealed;

/// <summary>
/// BMB-304: the verification of an encrypted copy fails CLOSED. A table that cannot be counted, or a search that cannot run, on both copies used to compare
/// equal (-1 and -1, "failed" and "failed"), so a copy whose search index nobody could read was marked as verified.
/// </summary>
public sealed class SealVerifierFailClosedTests
{
    private static IEnumerable<long> Ids(params long[] ids) => ids;

    private static IEnumerable<long> Throws()
    {
        yield return 1;
        throw new SqliteException("no such table: fts_article", 1);
    }

    private static IEnumerable<long> ThrowsAtOnce()
    {
        throw new SqliteException("no such table: fts_article", 1);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public void TheSameIdsInTheSameOrder_AreTheSame() => SealVerifier.SameOrderedIds(Ids(1, 5, 9), Ids(1, 5, 9)).Should().BeTrue();

    [Fact]
    public void AnEmptyAnswerOnBothSides_IsTheSame() => SealVerifier.SameOrderedIds(Ids(), Ids()).Should().BeTrue("a common word nobody uses finds nothing in either copy");

    [Theory]
    [InlineData(new long[] { 1, 5, 9 }, new long[] { 1, 5 })]
    [InlineData(new long[] { 1, 5 }, new long[] { 1, 5, 9 })]
    [InlineData(new long[] { 1, 5, 9 }, new long[] { 1, 9, 5 })]
    public void ADifferentAnswer_IsADifference(long[] source, long[] target) => SealVerifier.SameOrderedIds(source, target).Should().BeFalse();

    [Fact]
    public void BothReadersThatCannotRun_AreNotTheSame() => SealVerifier.SameOrderedIds(ThrowsAtOnce(), ThrowsAtOnce()).Should().BeFalse("two indexes nobody could read do not agree");

    [Fact]
    public void BothReadersThatFailAfterARow_AreNotTheSame() => SealVerifier.SameOrderedIds(Throws(), Throws()).Should().BeFalse();

    [Fact]
    public void OneReaderThatCannotRun_IsADifference()
    {
        SealVerifier.SameOrderedIds(ThrowsAtOnce(), Ids(1)).Should().BeFalse();
        SealVerifier.SameOrderedIds(Ids(1), ThrowsAtOnce()).Should().BeFalse();
    }

    private static SqliteConnection Open()
    {
        var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        return c;
    }

    [Fact]
    public void ASearchThatCannotRunOnEitherCopy_FailsTheVerification()
    {
        using var source = Open();
        using var target = Open();   // neither holds fts_article: the query fails on both

        var act = () => SealVerifier.Search(source, target, ["Quarterly report"]);

        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public void ASearchThatRunsAndAgrees_PassesAndOneThatDiffers_Fails()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, content='tbl_article')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title) VALUES (1, 'a1', 'Quarterly report'), (2, 'a2', 'Other')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        SealVerifier.Search(source, target, ["Quarterly report"]);   // both copies answer the same article id

        target.Execute("INSERT INTO tbl_article(rowid, id, title) VALUES (3, 'a3', 'Quarterly numbers')");
        target.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        var act = () => SealVerifier.Search(source, target, ["Quarterly report"]);
        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public void ASearchWhoseContentRowidDriftedOnTarget_FailsTheVerification()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, content='tbl_article')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title) VALUES (1, 'a1', 'Quarterly report'), (2, 'a2', 'Other')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        // Shift tbl_article rowids on target without updating fts_article: FTS alone still returns
        // the same rowid (1), so only a JOIN with tbl_article catches the mismatch.
        target.Execute("UPDATE tbl_article SET rowid = rowid + 100");
        target.Query<long>("SELECT rowid FROM fts_article WHERE fts_article MATCH 'Quarterly'").Should().Equal(1);

        var act = () => SealVerifier.Search(source, target, ["Quarterly report"]);
        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public async Task SealTo_And_VerifyFileAsync_WithDriftedRowids_SucceedsAndFixesSearch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bmb_sealdrift_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var sourcePath = Path.Combine(dir, "source.db");
        var targetPath = Path.Combine(dir, "target.db");
        var pageKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        try
        {
            using (var factory = new BeeMemoryBank.Storage.Sqlite.DbConnectionFactory(sourcePath))
            {
                await new BeeMemoryBank.Storage.Sqlite.MigrationRunner(factory).RunMigrationsAsync();
                using var conn = factory.CreateConnection();
                var now = DateTime.UtcNow.ToString("o");
                using var tx = conn.BeginTransaction();
                for (var i = 0; i < 300; i++)
                {
                    conn.Execute(
                        "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, @title, '/Ops', 'A', @now, @now)",
                        new { id = $"art-{i:D4}", title = $"Drift article alpha{i:D4} word{i % 13}", now }, tx);
                }
                tx.Commit();

                var aiSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ai'");
                var adSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ad'");
                conn.Execute("DROP TRIGGER trg_fts_article_ai; DROP TRIGGER trg_fts_article_ad;");
                conn.Execute("UPDATE tbl_article SET rowid = rowid + 500");
                conn.Execute(aiSql);
                conn.Execute(adSql);
                conn.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            SqliteConnection.ClearAllPools();

            var rebuilt = SealMigrationService.SealTo(sourcePath, targetPath, pageKey);
            rebuilt.Should().Equal("fts_article");
            await SealVerifier.VerifyFileAsync(sourcePath, targetPath, pageKey, "vault",
                new HashSet<string>(rebuilt, StringComparer.Ordinal));

            using var target = BeeMemoryBank.Storage.Sealed.SealedSqlite.OpenKeyed(targetPath, pageKey, readOnly: true);
            target.Query<string>(
                "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH 'alpha0042'")
                .Should().Equal("art-0042");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pageKey);
        }
    }

    [Fact]
    public async Task VerifyFileAsync_HealthySource_WithDeletedFtsIdxRow_FailsVerifyCounts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bmb_sealidx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var sourcePath = Path.Combine(dir, "source.db");
        var targetPath = Path.Combine(dir, "target.db");
        var pageKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        try
        {
            using (var factory = new BeeMemoryBank.Storage.Sqlite.DbConnectionFactory(sourcePath))
            {
                await new BeeMemoryBank.Storage.Sqlite.MigrationRunner(factory).RunMigrationsAsync();
                using var conn = factory.CreateConnection();
                var now = DateTime.UtcNow.ToString("o");
                for (var batch = 0; batch < 15; batch++)
                {
                    using var tx = conn.BeginTransaction();
                    for (var j = 0; j < 20; j++)
                    {
                        var i = batch * 20 + j;
                        conn.Execute(
                            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, @title, '/Ops', 'A', @now, @now)",
                            new { id = $"idx-{i:D4}", title = $"Drift article alpha{i:D4} word{i % 13}", now }, tx);
                    }
                    tx.Commit();
                }
                conn.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            SqliteConnection.ClearAllPools();

            var rebuilt = SealMigrationService.SealTo(sourcePath, targetPath, pageKey);
            rebuilt.Should().BeEmpty("a healthy source does not trigger any FTS5 rebuild");
            using (var target = BeeMemoryBank.Storage.Sealed.SealedSqlite.OpenKeyed(targetPath, pageKey, readOnly: false))
            {
                var victim = target.QuerySingle<(long SegId, byte[] Term)>(
                    "SELECT segid AS SegId, term AS Term FROM fts_article_idx ORDER BY segid, term LIMIT 1");
                var deleted = target.Execute(
                    "DELETE FROM fts_article_idx WHERE segid = @SegId AND term = @Term",
                    new { victim.SegId, victim.Term });
                deleted.Should().Be(1);
            }
            SqliteConnection.ClearAllPools();

            var act = async () => await SealVerifier.VerifyFileAsync(sourcePath, targetPath, pageKey, "vault",
                new HashSet<string>(rebuilt, StringComparer.Ordinal));
            var ex = await act.Should().ThrowAsync<SealMigrationException>();
            ex.Which.Code.Should().Be(SealFailures.VerifyCounts);
            ex.Which.Message.Should().Contain("fts_article_idx");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pageKey);
        }
    }

    [Fact]
    public async Task Search_WhenArticleFtsRebuilt_FailsVerifyTreeIfTargetIndexDropsSomeMatches()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bmb_sealself_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var sourcePath = Path.Combine(dir, "source.db");
        var targetPath = Path.Combine(dir, "target.db");
        var pageKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

        try
        {
            using (var factory = new BeeMemoryBank.Storage.Sqlite.DbConnectionFactory(sourcePath))
            {
                await new BeeMemoryBank.Storage.Sqlite.MigrationRunner(factory).RunMigrationsAsync();
                using var conn = factory.CreateConnection();
                var now = DateTime.UtcNow.ToString("o");
                for (var batch = 0; batch < 15; batch++)
                {
                    using var tx = conn.BeginTransaction();
                    for (var j = 0; j < 20; j++)
                    {
                        var i = batch * 20 + j;
                        conn.Execute(
                            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@id, @title, '/Ops', 'A', @now, @now)",
                            new { id = $"self-{i:D4}", title = $"Drift article alpha{i:D4} word{i % 13}", now }, tx);
                    }
                    tx.Commit();
                }

                var aiSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ai'");
                var adSql = conn.QuerySingle<string>("SELECT sql FROM sqlite_master WHERE type='trigger' AND name='trg_fts_article_ad'");
                conn.Execute("DROP TRIGGER trg_fts_article_ai; DROP TRIGGER trg_fts_article_ad;");
                conn.Execute("UPDATE tbl_article SET rowid = rowid + 500");
                conn.Execute(aiSql);
                conn.Execute(adSql);
                conn.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            SqliteConnection.ClearAllPools();

            var rebuilt = SealMigrationService.SealTo(sourcePath, targetPath, pageKey);
            rebuilt.Should().Equal("fts_article");

            // Drop one article's FTS entry from the rebuilt copy while keeping its tbl_article row.
            // Sample a DIFFERENT article whose title shares the word "Drift": the sampled article
            // itself IS still returned (299 matches instead of 300), proving Search does not weaken
            // to "something was found".
            using (var targetWrite = BeeMemoryBank.Storage.Sealed.SealedSqlite.OpenKeyed(targetPath, pageKey, readOnly: false))
            {
                var dropped = targetWrite.QuerySingle<(long RowId, string Title, string TreePath)>(
                    "SELECT rowid AS RowId, title AS Title, tree_path AS TreePath FROM tbl_article WHERE id = 'self-0000'");
                targetWrite.Execute(
                    "INSERT INTO fts_article(fts_article, rowid, title, tree_path) VALUES('delete', @RowId, @Title, @TreePath)",
                    new { dropped.RowId, dropped.Title, dropped.TreePath });
            }
            SqliteConnection.ClearAllPools();

            using var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            source.Open();
            using var target = BeeMemoryBank.Storage.Sealed.SealedSqlite.OpenKeyed(targetPath, pageKey, readOnly: true);

            // Sanity: sampled article is still found by "Drift", just with 299 instead of 300 matches.
            var ids = target.Query<string>(
                "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH '\"Drift\"'").ToList();
            ids.Should().Contain("self-0042").And.HaveCount(299);

            var act = () => SealVerifier.Search(source, target,
                [("self-0042", "Drift article alpha0042 word3")], articleFtsRebuilt: true);
            act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(pageKey);
        }
    }

    [Theory]
    [InlineData("Café report", "Cafe report", "a1", "Café report")]
    [InlineData("Café report", "Cafe report", "a2", "Cafe report")]
    [InlineData("alpha guide", "alpha₂ guide", "a1", "alpha guide")]
    [InlineData("İstanbul", "istanbul", "a1", "İstanbul")]
    [InlineData("İstanbul", "istanbul", "a2", "istanbul")]
    [InlineData("\u0451\u043b\u043a\u0430", "\u0435\u043b\u043a\u0430", "a1", "\u0451\u043b\u043a\u0430")]
    [InlineData("\u0451\u043b\u043a\u0430", "\u0435\u043b\u043a\u0430", "a2", "\u0435\u043b\u043a\u0430")]
    [InlineData("\u19B0\u19B0\u19B0 report", "other", "a1", "\u19B0\u19B0\u19B0 report")]
    [InlineData("\u19B0\u19B0\u19B0", "other", "a1", "\u19B0\u19B0\u19B0")]
    public void Search_WhenArticleFtsRebuilt_MatchesFts5TokenizationForUnicodeTitles(
        string title1, string title2, string sampledId, string sampledTitle)
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, tree_path, content='tbl_article')");
            c.Execute(
                "INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'a1', @t1, '/Ops'), (2, 'a2', @t2, '/Ops')",
                new { t1 = title1, t2 = title2 });
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        // Simulate shifted rowids on source so only the rebuilt target index is trustworthy.
        source.Execute("UPDATE tbl_article SET rowid = rowid + 500");

        SealVerifier.Search(source, target, [(sampledId, sampledTitle)], articleFtsRebuilt: true);
    }

    [Fact]
    public void Search_WhenArticleFtsRebuilt_SkipsEmojiOnlyTitle()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, tree_path, content='tbl_article')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'e1', '🎉🚀🔥', '/Ops')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        source.Execute("UPDATE tbl_article SET rowid = rowid + 500");

        SealVerifier.Search(source, target, [("e1", "🎉🚀🔥")], articleFtsRebuilt: true);
    }

    [Fact]
    public void Search_WhenArticleFtsRebuilt_FailsVerifyTreeWhenReferenceIndexCannotBeBuilt()
    {
        using var source = Open();
        using var target = Open();
        target.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
        target.Execute("INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'a1', 'Quarterly report', '/Ops')");
        // No fts_article virtual table in target: building the reference index from schema must fail closed.

        var act = () => SealVerifier.Search(source, target, [("a1", "Quarterly report")], articleFtsRebuilt: true);

        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public void Search_WhenArticleFtsRebuilt_PreservesCustomFts5TokenizerOptionsFromSchema()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, tree_path, content='tbl_article', tokenize='unicode61 remove_diacritics 0')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'a1', 'Café report', '/Ops'), (2, 'a2', 'Cafe report', '/Ops')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        // With remove_diacritics 0, 'Café' matches only row 1 while default unicode61 would match both.
        target.Query<long>("SELECT rowid FROM fts_article WHERE fts_article MATCH '\"Café\"'").Should().Equal(1);
        source.Execute("UPDATE tbl_article SET rowid = rowid + 500");

        SealVerifier.Search(source, target, [("a1", "Café report"), ("a2", "Cafe report")], articleFtsRebuilt: true);
    }

    [Fact]
    public void Search_WhenArticleFtsRebuilt_FailsVerifyTreeOnOrphanFtsRowid()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, tree_path, content='tbl_article')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'a1', 'Quarterly report', '/Ops')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        // Insert an orphan posting for a rowid that does not exist in tbl_article.
        target.Execute("INSERT INTO fts_article(rowid, title, tree_path) VALUES (999, 'Quarterly report', '/Ops')");
        // Sanity check: raw FTS returns [1, 999].
        target.Query<long>("SELECT rowid FROM fts_article WHERE fts_article MATCH '\"Quarterly\"' ORDER BY rowid").Should().Equal(1, 999);

        var act = () => SealVerifier.Search(source, target, [("a1", "Quarterly report")], articleFtsRebuilt: true);
        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public void Search_WhenArticleFtsRebuilt_FailsVerifyTreeOnShiftedTargetRowid()
    {
        using var source = Open();
        using var target = Open();
        foreach (var c in new[] { source, target })
        {
            c.Execute("CREATE TABLE tbl_article (id TEXT PRIMARY KEY, title TEXT, tree_path TEXT)");
            c.Execute("CREATE VIRTUAL TABLE fts_article USING fts5(title, tree_path, content='tbl_article')");
            c.Execute("INSERT INTO tbl_article(rowid, id, title, tree_path) VALUES (1, 'a1', 'Quarterly report', '/Ops')");
            c.Execute("INSERT INTO fts_article(fts_article) VALUES('rebuild')");
        }

        // Shift tbl_article rowids on target without rebuilding fts_article.
        target.Execute("UPDATE tbl_article SET rowid = rowid + 100");

        var act = () => SealVerifier.Search(source, target, [("a1", "Quarterly report")], articleFtsRebuilt: true);
        act.Should().Throw<SealMigrationException>().Which.Code.Should().Be(SealFailures.VerifyTree);
    }

    [Fact]
    public void SealVerifyInput_TracksVaultAndChatRebuiltIndexesSeparately()
    {
        var vaultSet = new HashSet<string>(StringComparer.Ordinal) { "fts_article" };
        var chatSet = new HashSet<string>(StringComparer.Ordinal) { "fts_chat" };

        var input = new SealVerifyInput("v", "vt", "c", "ct", "b", [1], 1, [[2]], vaultSet, chatSet);

        input.VaultRebuiltFtsIndexes.Should().BeEquivalentTo(["fts_article"]);
        input.ChatRebuiltFtsIndexes.Should().BeEquivalentTo(["fts_chat"]);
        input.VaultRebuiltFtsIndexes.Should().NotBeSameAs(input.ChatRebuiltFtsIndexes);
    }

    [Fact]
    public void ATableThatCannotBeCounted_FailsTheVerificationInsteadOfCountingMinusOne()
    {
        using var connection = Open();
        connection.Execute("CREATE TABLE tbl_a (x INTEGER); INSERT INTO tbl_a VALUES (1), (2)");

        SealVerifier.RowCount(connection, "tbl_a", "main").Should().Be(2);
        var act = () => SealVerifier.RowCount(connection, "tbl_missing", "main");

        var failure = act.Should().Throw<SealMigrationException>().Which;
        failure.Code.Should().Be(SealFailures.VerifyCounts);
        failure.Message.Should().Contain("could not be counted").And.NotContain("-1");
    }
}
