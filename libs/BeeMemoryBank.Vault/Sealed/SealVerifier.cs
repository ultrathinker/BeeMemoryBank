using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Boot;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Vault.Sealed;

/// <param name="VaultSource">The live plain vault database.</param>
/// <param name="VaultTarget">The sealed copy (<c>beememorybank.db.seal-new</c>).</param>
/// <param name="ChatSource">The live plain chat database, or null when the node has none.</param>
/// <param name="ChatTarget">The sealed copy of the chat database, or null.</param>
/// <param name="BootTarget">The boot store written for the targets.</param>
/// <param name="DatabaseKey">The database key the targets are sealed under.</param>
/// <param name="Generation">Its generation (1 at the migration).</param>
/// <param name="CandidateDeks">The master DEKs of the session, current first; the verifier copies what it needs and never clears them.</param>
/// <param name="VaultRebuiltFtsIndexes">FTS5 indexes rebuilt on the target vault copy by <c>SealMigrationService.SealTo</c> in this run.
/// When <c>null</c> (not supplied), verification fails closed and treats no index as rebuilt: every shadow table is strictly
/// compared and <c>Search</c> compares source and target directly. (Resume after a crash never invokes <c>SealVerifier</c>:
/// <c>SealJournal.Building</c> discards targets and <c>SealJournal.Verified</c> completes the swap without re-verifying.)</param>
/// <param name="ChatRebuiltFtsIndexes">FTS5 indexes rebuilt on the target chat copy by <c>SealMigrationService.SealTo</c> in this run,
/// tracked separately from the vault copy. When <c>null</c>, every shadow table of the chat database is strictly compared.</param>
public sealed record SealVerifyInput(string VaultSource, string VaultTarget, string? ChatSource, string? ChatTarget, string BootTarget,
    byte[] DatabaseKey, int Generation, IReadOnlyList<byte[]> CandidateDeks,
    IReadOnlySet<string>? VaultRebuiltFtsIndexes = null,
    IReadOnlySet<string>? ChatRebuiltFtsIndexes = null);

/// <summary>
/// Verification of the migration targets before the journal says <c>verified</c> (docs/design/step-b-spec.md 10.5, MUST): the targets are read
/// through keyed connections and compared with the live files. Any difference is a <see cref="SealMigrationException"/> with the code of the check
/// that failed (<c>verify_integrity</c>, <c>verify_counts</c>, <c>verify_sentinel</c>, <c>verify_bodies</c>, <c>verify_tree</c>, <c>verify_scan</c>,
/// <c>verify_boot</c>); the node is unchanged. Every connection and pool it opens is closed before it returns, so the targets can be renamed.
/// </summary>
public static class SealVerifier
{
    private const int SampleCount = 20;
    private const int MinNeedleBytes = 8;

    private static ReadOnlySpan<byte> SqliteMagic => "SQLite format 3\0"u8;

    public static async Task VerifyAsync(SealVerifyInput input, CancellationToken ct = default)
    {
        var tdek = new IDEK(input.CandidateDeks);
        var service = new DatabaseKeyService(new BootStore(input.BootTarget), new BootDbKeyStore(new BootStoreConnectionFactory(input.BootTarget)));
        byte[] vaultKey = service.DerivePageKey(input.DatabaseKey, DbPurposes.Vault);
        byte[] chatKey = service.DerivePageKey(input.DatabaseKey, DbPurposes.Chat);
        try
        {
            var vaultKeys = new InMemoryVaultKeySource(vaultKey, chatKey);

            var vaultRebuilt = input.VaultRebuiltFtsIndexes;
            var chatRebuilt = input.ChatRebuiltFtsIndexes;
            await VerifyFileAsync(input.VaultSource, input.VaultTarget, vaultKey, "vault", vaultRebuilt);
            if (input.ChatSource is not null && input.ChatTarget is not null)
                await VerifyFileAsync(input.ChatSource, input.ChatTarget, chatKey, "chat", chatRebuilt);

            // The vault's own checks: log position, migration ledger, sentinel, bodies, tree, search.
            using (var source = OpenPlain(input.VaultSource))
            using (var target = SealedSqlite.OpenKeyed(input.VaultTarget, vaultKey, readOnly: true))
            {
                Counts(source, target, input.VaultTarget);
                LogPosition(source, target);
                Sentinel(target, tdek);
                var sample = Tree(source, target);
                await Bodies(input.VaultTarget, vaultKeys, target, tdek);
                Search(source, target, sample.Articles, articleFtsRebuilt: vaultRebuilt?.Contains("fts_article") == true);
                RawScan(input.VaultTarget, sample);
            }
            if (input.ChatTarget is not null) RawScan(input.ChatTarget, new Sample([], []));

            await BootAsync(input, service, tdek, vaultKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            CryptographicOperations.ZeroMemory(chatKey);
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class IDEK(IReadOnlyList<byte[]> candidates)
    {
        public IReadOnlyList<byte[]> Candidates { get; } = candidates;
    }

    private sealed record Sample(IReadOnlyList<(string Id, string Title)> Articles, IReadOnlyList<string> Paths);

    private static SqliteConnection OpenPlain(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    // ---- 1. integrity -----------------------------------------------------------------------------------------------------------------

    internal static async Task VerifyFileAsync(string sourcePath, string targetPath, byte[] key, string label,
        IReadOnlySet<string>? rebuiltFtsIndexes = null)
    {
        try
        {
            using var target = SealedSqlite.OpenKeyed(targetPath, key, readOnly: true);
            var integrity = (await target.QueryAsync<string>("PRAGMA integrity_check")).ToList();
            if (integrity.Count != 1 || integrity[0] != "ok")
                throw new SealMigrationException(SealFailures.VerifyIntegrity, $"The encrypted copy of the {label} database failed its integrity check.");
            var foreignKeys = (await target.QueryAsync("PRAGMA foreign_key_check")).ToList();
            if (foreignKeys.Count > 0)
                throw new SealMigrationException(SealFailures.VerifyIntegrity, $"The encrypted copy of the {label} database has broken references.");
            using var source = OpenPlain(sourcePath);
            var sourceTables = Tables(source);
            var targetTables = Tables(target);
            if (!sourceTables.SequenceEqual(targetTables, StringComparer.Ordinal))
                throw new SealMigrationException(SealFailures.VerifyCounts, $"The encrypted copy of the {label} database does not have the tables of the original.");
            // Skip shadow-table row counts ONLY for FTS5 indexes that SealTo actually rebuilt on
            // the target (segment consolidation changes shadow row counts). Shadow tables of every
            // index that was not rebuilt are still strictly compared against the source.
            var skippedShadowTables = RebuiltShadowTables(rebuiltFtsIndexes);
            foreach (var table in sourceTables)
            {
                if (skippedShadowTables.Contains(table)) continue;
                var (inSource, inTarget) = (RowCount(source, table, label), RowCount(target, table, label));
                if (inSource != inTarget)
                    throw new SealMigrationException(SealFailures.VerifyCounts,
                        $"The encrypted copy of the {label} database holds a different number of rows than the original (table {table}: {inSource} and {inTarget}).");
            }
        }
        catch (VaultKeyMismatchException)
        {
            throw new SealMigrationException(SealFailures.VerifyIntegrity, $"The encrypted copy of the {label} database does not open with its key.");
        }
        catch (SqliteException ex)
        {
            throw new SealMigrationException(SealFailures.VerifyIntegrity, $"The encrypted copy of the {label} database could not be read (SQLite result {ex.SqliteErrorCode}).");
        }
    }

    private static List<string> Tables(SqliteConnection c) =>
        c.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name").ToList();

    private static HashSet<string> RebuiltShadowTables(IReadOnlySet<string>? rebuiltFtsIndexes)
    {
        var shadow = new HashSet<string>(StringComparer.Ordinal);
        if (rebuiltFtsIndexes is null || rebuiltFtsIndexes.Count == 0) return shadow;
        foreach (var vt in rebuiltFtsIndexes)
            foreach (var suffix in new[] { "_config", "_content", "_data", "_docsize", "_idx" })
                shadow.Add(vt + suffix);
        return shadow;
    }

    /// <summary>
    /// The rows of a table. A table that cannot be counted (a search index whose module is not loaded, a damaged one) fails the verification: it used to count -1 on
    /// both sides, which compares equal, so a copy whose index nobody could read was marked as verified.
    /// </summary>
    internal static long RowCount(SqliteConnection c, string table, string label)
    {
        try { return c.ExecuteScalar<long>($"SELECT COUNT(*) FROM \"{table.Replace("\"", "\"\"")}\""); }
        catch (SqliteException ex)
        {
            throw new SealMigrationException(SealFailures.VerifyCounts,
                $"The {label} database could not be checked: the table {table} could not be counted (SQLite result {ex.SqliteErrorCode}).");
        }
    }

    // ---- 2. counts, the ledger and the log position -------------------------------------------------------------------------------------

    private static void Counts(SqliteConnection source, SqliteConnection target, string targetPath)
    {
        string Ledger(SqliteConnection c) => Hash(c.Query<(long, string)>("SELECT version, filename FROM tbl_migration ORDER BY version, filename", buffered: false).Select(r => $"{r.Item1}|{r.Item2}"));
        if (Ledger(source) != Ledger(target))
            throw new SealMigrationException(SealFailures.VerifyCounts, "The encrypted copy has a different migration history than the original.");
    }

    private static void LogPosition(SqliteConnection source, SqliteConnection target)
    {
        long? Max(SqliteConnection c) => c.ExecuteScalar<long?>("SELECT MAX(sequence_num) FROM tbl_event");
        long? Seq(SqliteConnection c) => c.ExecuteScalar<long?>("SELECT seq FROM sqlite_sequence WHERE name = 'tbl_event'");
        if (Max(source) != Max(target) || Seq(source) != Seq(target))
            throw new SealMigrationException(SealFailures.VerifyCounts, "The log position of the encrypted copy differs from the original: no log position may be lowered or reused.");
    }

    // ---- 3. the sentinel --------------------------------------------------------------------------------------------------------------

    private static void Sentinel(SqliteConnection target, IDEK deks)
    {
        var sentinel = target.ExecuteScalar<byte[]?>("SELECT sentinel_value FROM tbl_node_identity LIMIT 1");
        if (MasterKeyManager.IsSentinelMissing(sentinel)) return;   // a vault that never had one (NULL or empty) has nothing to check
        if (!deks.Candidates.Any(dek => MasterKeyManager.VerifySentinel(sentinel!, dek)))
            throw new SealMigrationException(SealFailures.VerifySentinel, "The master key of this node does not open the encrypted copy.");
    }

    // ---- 4. article bodies --------------------------------------------------------------------------------------------------------------

    private static async Task Bodies(string targetPath, IVaultKeySource keys, SqliteConnection target, IDEK deks)
    {
        var ids = target.Query<string>("SELECT id FROM tbl_article ORDER BY RANDOM() LIMIT @n", new { n = SampleCount }).ToList();
        if (ids.Count == 0) return;
        using var factory = new DbConnectionFactory(targetPath, keys);
        var repository = new ArticleBodyRepository(factory);
        foreach (var text in ids)
        {
            if (!Guid.TryParse(text, out var id)) continue;
            var body = await repository.GetByArticleIdAsync(id);
            if (body is null) continue;   // a body that was never written (or hard-deleted): nothing to decrypt
            var opened = false;
            foreach (var dek in deks.Candidates)
            {
                try
                {
                    var articleDek = EnvelopeFraming.Article.UnwrapDek(id, body.EncryptedDek, body.DekIV, dek);
                    try
                    {
                        _ = EnvelopeFraming.Article.DecryptBodyText(id, body.EncryptedDek, articleDek, body.Ciphertext, body.IV);
                        opened = true;
                    }
                    finally { CryptographicOperations.ZeroMemory(articleDek); }
                    if (opened) break;
                }
                catch (CryptographicException) { }
            }
            if (!opened)
                throw new SealMigrationException(SealFailures.VerifyBodies, "An article of the encrypted copy cannot be decrypted with this node's master key.");
        }
    }

    // ---- 5. folders, titles and search ----------------------------------------------------------------------------------------------------

    private static Sample Tree(SqliteConnection source, SqliteConnection target)
    {
        // Streamed (buffered: false): the hash is fed row by row, so a vault of a million notes is not held in memory as a list twice over (BMB-304).
        string Folders(SqliteConnection c) => Hash(c.Query<(string, string)>("SELECT id, path FROM tbl_folder ORDER BY id", buffered: false).Select(r => $"{r.Item1}|{r.Item2}"));
        string Titles(SqliteConnection c) => Hash(c.Query<(string, string?)>("SELECT id, title FROM tbl_article ORDER BY id", buffered: false).Select(r => $"{r.Item1}|{r.Item2}"));
        if (Folders(source) != Folders(target) || Titles(source) != Titles(target))
            throw new SealMigrationException(SealFailures.VerifyTree, "The folders or titles of the encrypted copy differ from the original.");

        var articles = source.Query<(string Id, string? Title)>(
                "SELECT id, title FROM tbl_article WHERE title IS NOT NULL AND title <> '' ORDER BY RANDOM() LIMIT @n",
                new { n = SampleCount })
            .Select(a => (a.Id, a.Title!)).ToList();
        var paths = source.Query<string?>("SELECT path FROM tbl_folder WHERE path IS NOT NULL ORDER BY RANDOM() LIMIT @n", new { n = SampleCount })
            .Where(t => !string.IsNullOrEmpty(t)).Select(t => t!).ToList();
        return new Sample(articles, paths);
    }

    private static readonly char[] WordSeparators = [' ', '-', '_', '.', ',', ':', ';', '/', '\\'];

    private static string? FirstSearchWord(string title) =>
        title.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(w => w.Length >= 3 && w.All(char.IsLetterOrDigit));

    private const string RefFtsTable = "fts_article_ref";

    private static readonly Regex UsingFts5Regex = new(@"\bUSING\s+fts5\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string QuoteIdent(string ident) => "\"" + ident.Replace("\"", "\"\"") + "\"";

    private static bool TryBuildReferenceFtsPlan(string? schemaSql, string refTableName, out string createSql, out List<string> columns)
    {
        createSql = string.Empty;
        columns = [];
        if (string.IsNullOrWhiteSpace(schemaSql)) return false;

        var match = UsingFts5Regex.Match(schemaSql);
        if (!match.Success) return false;

        var openIdx = match.Index + match.Length - 1;
        var closeIdx = FindMatchingCloseParen(schemaSql, openIdx);
        if (closeIdx < 0) return false;

        var inner = schemaSql[(openIdx + 1)..closeIdx];
        var parts = SplitTopLevelComma(inner);
        var keptParts = new List<string>(parts.Count + 1);
        foreach (var rawPart in parts)
        {
            var part = rawPart.Trim();
            if (part.Length == 0) continue;

            var eqIdx = FindTopLevelEquals(part);
            if (eqIdx >= 0)
            {
                var key = part[..eqIdx].Trim().ToLowerInvariant();
                if (key == "content") continue;
                if (key == "content_rowid")
                {
                    var val = UnquoteSimple(part[(eqIdx + 1)..].Trim()).ToLowerInvariant();
                    if (val is not ("rowid" or "_rowid_" or "oid"))
                        return false;
                    continue;
                }
                keptParts.Add(part);
            }
            else
            {
                if (!TryReadLeadingIdentifier(part, out var colName))
                    return false;
                columns.Add(colName);
                keptParts.Add(part);
            }
        }

        if (columns.Count == 0) return false;
        keptParts.Add("content=''");
        createSql = $"CREATE VIRTUAL TABLE {QuoteIdent(refTableName)} USING fts5({string.Join(", ", keptParts)})";
        return true;
    }

    private static int FindMatchingCloseParen(string sql, int openIdx)
    {
        var depth = 0;
        for (var i = openIdx; i < sql.Length; i++)
        {
            var ch = sql[i];
            if (ch is '\'' or '"' or '`')
            {
                i = SkipQuoted(sql, i, ch);
                if (i < 0) return -1;
            }
            else if (ch == '[')
            {
                i = sql.IndexOf(']', i + 1);
                if (i < 0) return -1;
            }
            else if (ch == '(') depth++;
            else if (ch == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int SkipQuoted(string sql, int start, char quote)
    {
        for (var i = start + 1; i < sql.Length; i++)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote) { i++; continue; }
                return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevelComma(string text)
    {
        var result = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\'' or '"' or '`')
            {
                var end = SkipQuoted(text, i, ch);
                if (end < 0) break;
                i = end;
            }
            else if (ch == '[')
            {
                var end = text.IndexOf(']', i + 1);
                if (end < 0) break;
                i = end;
            }
            else if (ch == '(') depth++;
            else if (ch == ')' && depth > 0) depth--;
            else if (ch == ',' && depth == 0)
            {
                result.Add(text[start..i]);
                start = i + 1;
            }
        }
        result.Add(text[start..]);
        return result;
    }

    private static int FindTopLevelEquals(string text)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\'' or '"' or '`')
            {
                var end = SkipQuoted(text, i, ch);
                if (end < 0) return -1;
                i = end;
            }
            else if (ch == '[')
            {
                var end = text.IndexOf(']', i + 1);
                if (end < 0) return -1;
                i = end;
            }
            else if (ch == '(') depth++;
            else if (ch == ')' && depth > 0) depth--;
            else if (ch == '=' && depth == 0) return i;
        }
        return -1;
    }

    private static string UnquoteSimple(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '\'' && value[^1] == '\'') ||
             (value[0] == '"' && value[^1] == '"') ||
             (value[0] == '`' && value[^1] == '`') ||
             (value[0] == '[' && value[^1] == ']')))
            return value[1..^1];
        return value;
    }

    private static bool TryReadLeadingIdentifier(string text, out string name)
    {
        name = string.Empty;
        var span = text.AsSpan().TrimStart();
        if (span.IsEmpty) return false;
        var first = span[0];
        if (first is '"' or '`' or '\'')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < span.Length; i++)
            {
                if (span[i] == first)
                {
                    if (i + 1 < span.Length && span[i + 1] == first) { sb.Append(first); i++; continue; }
                    name = sb.ToString();
                    return name.Length > 0;
                }
                sb.Append(span[i]);
            }
            return false;
        }
        if (first == '[')
        {
            var end = span.IndexOf(']');
            if (end <= 1) return false;
            name = span[1..end].ToString();
            return true;
        }
        var len = 0;
        while (len < span.Length && (char.IsLetterOrDigit(span[len]) || span[len] == '_')) len++;
        if (len == 0) return false;
        name = span[..len].ToString();
        return true;
    }

    private static SqliteConnection BuildInMemoryReferenceIndex(SqliteConnection target)
    {
        string? schemaSql;
        try
        {
            schemaSql = target.ExecuteScalar<string?>(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'fts_article'");
        }
        catch (SqliteException ex)
        {
            throw new SealMigrationException(SealFailures.VerifyTree,
                $"The search index definition could not be read from the encrypted copy (SQLite result {ex.SqliteErrorCode}).");
        }

        if (!TryBuildReferenceFtsPlan(schemaSql, RefFtsTable, out var createSql, out var columns))
            throw new SealMigrationException(SealFailures.VerifyTree,
                "The reference search index could not be built from the encrypted copy's schema.");

        var refConn = new SqliteConnection("Data Source=:memory:;Pooling=false");
        try
        {
            refConn.Open();
            refConn.Execute("PRAGMA temp_store = MEMORY;");
            refConn.Execute(createSql);

            var selectCols = string.Join(", ", columns.Select(QuoteIdent));
            var paramNames = string.Join(", ", Enumerable.Range(0, columns.Count).Select(i => $"@c{i}"));
            var selectSql = $"SELECT rowid, {selectCols} FROM tbl_article";
            var insertSql = $"INSERT INTO {QuoteIdent(RefFtsTable)}(rowid, {selectCols}) VALUES (@rowid, {paramNames})";

            using var refTx = refConn.BeginWriteTransaction();
            using var insertCmd = refConn.CreateCommand();
            insertCmd.Transaction = refTx;
            insertCmd.CommandText = insertSql;
            var rowIdParam = insertCmd.CreateParameter();
            rowIdParam.ParameterName = "@rowid";
            insertCmd.Parameters.Add(rowIdParam);
            var colParams = new SqliteParameter[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var p = insertCmd.CreateParameter();
                p.ParameterName = $"@c{i}";
                insertCmd.Parameters.Add(p);
                colParams[i] = p;
            }

            using var readCmd = target.CreateCommand();
            readCmd.CommandText = selectSql;
            using var reader = readCmd.ExecuteReader();
            while (reader.Read())
            {
                rowIdParam.Value = reader.GetInt64(0);
                for (var i = 0; i < columns.Count; i++)
                    colParams[i].Value = reader.IsDBNull(i + 1) ? DBNull.Value : reader.GetValue(i + 1);
                insertCmd.ExecuteNonQuery();
            }
            refTx.Commit();
            return refConn;
        }
        catch (SqliteException ex)
        {
            refConn.Dispose();
            throw new SealMigrationException(SealFailures.VerifyTree,
                $"The reference search index could not be built in memory (SQLite result {ex.SqliteErrorCode}).");
        }
        catch
        {
            refConn.Dispose();
            throw;
        }
    }

    internal static void Search(SqliteConnection source, SqliteConnection target, IReadOnlyList<string> titles) =>
        Search(source, target, titles.Select(t => (string.Empty, t)).ToList(), articleFtsRebuilt: false);

    internal static void Search(SqliteConnection source, SqliteConnection target,
        IReadOnlyList<(string Id, string Title)> articles, bool articleFtsRebuilt)
    {
        if (!articleFtsRebuilt)
        {
            foreach (var (_, title) in articles.Take(5))
            {
                var word = FirstSearchWord(title);
                if (word is null) continue;
                var query = "\"" + word + "\"";
                // Two readers side by side, row by row (buffered: false): a common word matches every note of a big vault, and a list per side would hold them all.
                // Join against tbl_article so a drifted rowid in fts_article fails verification even if the FTS shadow table alone holds the same rowids.
                IEnumerable<string> MatchIds(SqliteConnection c) =>
                    c.Query<string>(
                        "SELECT a.id FROM fts_article f JOIN tbl_article a ON a.rowid = f.rowid WHERE fts_article MATCH @q ORDER BY a.id",
                        new { q = query }, buffered: false);

                if (!SameOrdered(MatchIds(source), MatchIds(target), StringComparer.Ordinal))
                    throw new SealMigrationException(SealFailures.VerifyTree, "A search in the encrypted copy finds other articles than in the original, or could not be run on one of them.");
            }
            return;
        }

        // When SealTo rebuilt fts_article, the source index is known to have drifted and cannot
        // be trusted as the oracle. Collect the searchable queries from the sampled articles,
        // then build a contentless in-memory FTS5 reference index using the exact same schema
        // definition as target's fts_article and populated from target's tbl_article. Plaintext
        // titles never touch disk, and tokenization is performed solely by FTS5 itself.
        var sampled = new List<(string Id, string Word)>(5);
        foreach (var (articleId, title) in articles.Take(5))
        {
            var word = FirstSearchWord(title);
            if (word is not null)
                sampled.Add((articleId, word));
        }
        if (sampled.Count == 0) return;

        using var refConn = BuildInMemoryReferenceIndex(target);
        foreach (var (articleId, word) in sampled)
        {
            var query = "\"" + word + "\"";
            long? targetRowId = null;
            if (!string.IsNullOrEmpty(articleId))
            {
                targetRowId = target.ExecuteScalar<long?>(
                    "SELECT rowid FROM tbl_article WHERE id = @id", new { id = articleId });
                if (targetRowId is null)
                    throw new SealMigrationException(SealFailures.VerifyTree, "A sampled article is missing from the encrypted copy.");
            }

            var expectedHasSelf = targetRowId is null;
            var actualHasSelf = targetRowId is null;
            IEnumerable<long> ExpectedRowIds()
            {
                foreach (var rowId in refConn.Query<long>(
                    $"SELECT rowid FROM {QuoteIdent(RefFtsTable)} WHERE {QuoteIdent(RefFtsTable)} MATCH @q ORDER BY rowid",
                    new { q = query }, buffered: false))
                {
                    if (targetRowId.HasValue && rowId == targetRowId.Value)
                        expectedHasSelf = true;
                    yield return rowId;
                }
            }

            IEnumerable<long> ActualRowIds()
            {
                foreach (var rowId in target.Query<long>(
                    "SELECT rowid FROM fts_article WHERE fts_article MATCH @q ORDER BY rowid",
                    new { q = query }, buffered: false))
                {
                    if (targetRowId.HasValue && rowId == targetRowId.Value)
                        actualHasSelf = true;
                    yield return rowId;
                }
            }

            // If the in-memory FTS5 reference index itself does not return the sampled article for a
            // candidate word from its own title, FTS5 does not treat that text as a token for the
            // article: skip the self-match requirement while still requiring both indexes to agree.
            if (!SameOrderedIds(ExpectedRowIds(), ActualRowIds()) || (expectedHasSelf && !actualHasSelf))
                throw new SealMigrationException(SealFailures.VerifyTree,
                    "A search in the encrypted copy does not match the reference search index built from its articles.");
        }
    }

    /// <summary>
    /// Whether two ordered streams of row ids are the same, read one row at a time from each and never held (BMB-304: the memory of this check does not
    /// grow with the number of matches). A reader that fails is NOT the same as the other one (fail closed): the word is a quoted run of letters and digits, so a
    /// query that cannot run means the index is missing or damaged, and two copies whose indexes nobody could read are not two copies that agree.
    /// </summary>
    internal static bool SameOrderedIds(IEnumerable<long> source, IEnumerable<long> target) =>
        SameOrdered(source, target, EqualityComparer<long>.Default);

    internal static bool SameOrdered<T>(IEnumerable<T> source, IEnumerable<T> target, IEqualityComparer<T> comparer)
    {
        using var a = source.GetEnumerator();
        using var b = target.GetEnumerator();
        var failedA = false;
        var failedB = false;
        while (true)
        {
            var hasA = Step(a, ref failedA);
            var hasB = Step(b, ref failedB);
            if (failedA || failedB) return false;
            if (hasA != hasB) return false;
            if (!hasA) return true;
            if (!comparer.Equals(a.Current, b.Current)) return false;
        }
    }

    private static bool Step<T>(IEnumerator<T> reader, ref bool failed)
    {
        try { return reader.MoveNext(); }
        catch (SqliteException) { failed = true; return false; }
    }

    // ---- 6. raw bytes: no magic, no title ----------------------------------------------------------------------------------------------------

    private static void RawScan(string targetPath, Sample sample)
    {
        using var fs = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[16];
        if (fs.Read(head) == head.Length && head.SequenceEqual(SqliteMagic))
            throw new SealMigrationException(SealFailures.VerifyScan, "The encrypted copy starts like a plain SQLite file.");

        var needles = sample.Articles.Select(a => a.Title).Concat(sample.Paths).Select(Encoding.UTF8.GetBytes).Where(b => b.Length >= MinNeedleBytes).Distinct(new BytesComparer()).ToList();
        if (needles.Count == 0) return;
        fs.Position = 0;
        var overlap = needles.Max(n => n.Length) - 1;
        var buffer = new byte[1 << 20];
        var carried = 0;
        int read;
        while ((read = fs.Read(buffer, carried, buffer.Length - carried)) > 0)
        {
            var span = buffer.AsSpan(0, carried + read);
            foreach (var needle in needles)
                if (span.IndexOf(needle) >= 0)
                    throw new SealMigrationException(SealFailures.VerifyScan, "A title or a folder name is readable in the encrypted copy.");
            carried = Math.Min(overlap, span.Length);
            span[^carried..].CopyTo(buffer);
        }
    }

    private sealed class BytesComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x is not null && y is not null && x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] obj) => obj.Length == 0 ? 0 : HashCode.Combine(obj.Length, obj[0], obj[^1]);
    }

    // ---- 7. the boot store ----------------------------------------------------------------------------------------------------------------

    private static async Task BootAsync(SealVerifyInput input, DatabaseKeyService service, IDEK deks, byte[] vaultKey)
    {
        try
        {
            if (!VaultStoreFiles.HasSqliteMagic(input.BootTarget) || VaultStoreFiles.ReadApplicationId(input.BootTarget) != VaultStoreFiles.BootApplicationId)
                throw new SealMigrationException(SealFailures.VerifyBoot, "The boot store of the encrypted copy is not a boot store.");

            // One door per key slot and per agent that can unlock.
            using var source = OpenPlain(input.VaultSource);
            var slotIds = source.Query<long>("SELECT slot_id FROM tbl_key_slot").OrderBy(x => x).ToList();
            var agentIds = source.Query<long>("SELECT id FROM tbl_agent WHERE encrypted_dek IS NOT NULL AND status = 'A'").OrderBy(x => x).ToList();
            var doors = await new BootDoorStore(new BootStoreConnectionFactory(input.BootTarget)).ListAsync(ct: default);
            if (!doors.Where(d => d.Kind == BootDoorKinds.Slot).Select(d => d.SourceId).Distinct().OrderBy(x => x).SequenceEqual(slotIds)
                || !doors.Where(d => d.Kind == BootDoorKinds.Agent).Select(d => d.SourceId).Distinct().OrderBy(x => x).SequenceEqual(agentIds))
                throw new SealMigrationException(SealFailures.VerifyBoot, "The boot store of the encrypted copy lacks a door of the original.");

            // The database key unwraps with the session's master key, and the page key derived from it is the one the targets were sealed with.
            var unwrapped = await service.TryUnwrapAsync(deks.Candidates[0]);
            if (unwrapped is null)
                throw new SealMigrationException(SealFailures.VerifyBoot, "The database key in the boot store does not open with this node's master key.");
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(unwrapped, input.DatabaseKey))
                    throw new SealMigrationException(SealFailures.VerifyBoot, "The database key in the boot store is not the key the copy was sealed with.");
                var derived = service.DerivePageKey(unwrapped, DbPurposes.Vault);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(derived, vaultKey))
                        throw new SealMigrationException(SealFailures.VerifyBoot, "The page key of the boot store does not open the encrypted copy.");
                }
                finally { CryptographicOperations.ZeroMemory(derived); }
            }
            finally { CryptographicOperations.ZeroMemory(unwrapped); }
        }
        catch (SqliteException ex)
        {
            throw new SealMigrationException(SealFailures.VerifyBoot, $"The boot store of the encrypted copy could not be read (SQLite result {ex.SqliteErrorCode}).");
        }
    }

    private static string Hash(IEnumerable<string> rows)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in rows)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(row));
            sha.AppendData("\n"u8);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
