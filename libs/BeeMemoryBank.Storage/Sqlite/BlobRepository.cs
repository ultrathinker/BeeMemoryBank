using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

public class BlobRepository(DbConnectionFactory factory) : BaseRepository(factory), IBlobRepository
{
    // SQLite's default bound-parameter ceiling is 32766 on current builds but was 999 on older
    // ones; Dapper expands an IN (@hashes) list into one parameter per element. 500 keeps every
    // query far under either limit and the SQL text small enough not to matter.
    private const int InListChunk = 500;
    private const int CandidateScanChunk = 2000;

    /// <summary>
    /// Every column (outside <c>tbl_event</c>'s JSON payload) that holds a <c>tbl_blob.hash</c>
    /// reference. Both phase 1 (pre-lock read snapshot) and phase 2 (re-check inside
    /// <c>BEGIN IMMEDIATE</c>) read from this same list so a new referencing table — for example a
    /// future migration storing replaced article versions — cannot be added to one phase and
    /// forgotten in the other. Keep this list and the schema guard test in
    /// <c>BlobSweepRaceTests</c> updated together whenever a table begins referencing <c>tbl_blob</c>
    /// (and update <c>RowResealStep.ReferencedBlobs</c> in <c>BeeMemoryBank.Rekey</c> as well, except
    /// for <c>tbl_baseline_blob</c> which offline re-key clears).
    /// </summary>
    internal static readonly (string Table, string Column)[] ReferencedColumns =
    [
        ("tbl_article_body", "ciphertext_hash"),
        ("tbl_article_version", "ciphertext_hash"),
        ("tbl_media", "ciphertext_sha256"),
        ("tbl_baseline_blob", "hash"),
    ];

    /// <summary>
    /// Test seam: invoked after the pre-lock reference/candidate scan completes and immediately
    /// before <see cref="SweepUnreferencedAsync"/> acquires the write lock (<c>BEGIN IMMEDIATE</c>).
    /// </summary>
    internal Action? BeforeWriteLock { get; set; }

    public async Task<string> StoreAsync(byte[] data, System.Data.IDbTransaction? transaction = null)
    {
        var conn = transaction?.Connection ?? OpenConnection();
        try
        {
            return await StoreOnAsync(conn, transaction, data);
        }
        finally
        {
            if (transaction == null) conn.Dispose();
        }
    }

    /// <summary>
    /// The one statement that puts bytes into tbl_blob — ArticleBodyRepository and
    /// ArticleVersionRepository call this too, so the row-referencing tables and the store never
    /// disagree on how a blob is written.
    ///
    /// On conflict the row is kept but its created_at is REFRESHED. That restarts the garbage
    /// collector's grace period for a blob that is being adopted again: a blob stored hours ago,
    /// since orphaned (its article deleted, its events compacted), is re-referenced by a new save of
    /// identical ciphertext. With a plain INSERT OR IGNORE its created_at would stay old, and a
    /// sweep landing between this statement and the row that references it — possible whenever the
    /// caller passes no transaction — would delete a blob about to be needed. With the refresh it
    /// is young again and immune for the full grace period.
    /// </summary>
    internal static async Task<string> StoreOnAsync(System.Data.IDbConnection conn, System.Data.IDbTransaction? transaction, byte[] data)
    {
        var hash = BlobHash.Compute(data);
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_blob (hash, data, size, created_at)
              VALUES (@hash, @data, @size, @createdAt)
              ON CONFLICT (hash) DO UPDATE SET created_at = excluded.created_at",
            new { hash, data, size = data.LongLength, createdAt = UtcNow() }, transaction);
        return hash;
    }

    public async Task<byte[]?> GetAsync(string hash)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<byte[]>(
            "SELECT data FROM tbl_blob WHERE hash = @hash", new { hash });
    }

    public async Task<long?> GetLengthAsync(string hash)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<long?>(
            "SELECT length(data) FROM tbl_blob WHERE hash = @hash", new { hash });
    }

    public async Task<HashSet<string>> GetExistingAsync(IReadOnlyCollection<string> hashes)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (hashes.Count == 0) return found;

        using var conn = OpenConnection();
        foreach (var chunk in hashes.Distinct(StringComparer.Ordinal).Chunk(InListChunk))
        {
            var rows = await conn.QueryAsync<string>(
                "SELECT hash FROM tbl_blob WHERE hash IN @chunk", new { chunk });
            found.UnionWith(rows);
        }
        return found;
    }

    public async Task<List<StoredBlob>> GetManyAsync(IReadOnlyCollection<string> hashes, long byteBudget)
    {
        var result = new List<StoredBlob>();
        if (hashes.Count == 0) return result;

        using var conn = OpenConnection();
        long total = 0;
        var budgetHit = false;
        foreach (var chunk in hashes.Distinct(StringComparer.Ordinal).Chunk(InListChunk))
        {
            // Sizes first, bytes second: deciding what fits from the 8-byte size column avoids
            // pulling megabytes of blob data off disk only to discard them past the budget.
            var sizes = await conn.QueryAsync<(string Hash, long Size)>(
                "SELECT hash, size FROM tbl_blob WHERE hash IN @chunk", new { chunk });

            var take = new List<string>();
            foreach (var (hash, size) in sizes)
            {
                // Always admit the first blob even if it alone exceeds the budget — otherwise a
                // caller paging through a list could never get past it.
                if (result.Count + take.Count > 0 && total + size > byteBudget)
                {
                    budgetHit = true;
                    break;
                }
                take.Add(hash);
                total += size;
            }

            if (take.Count > 0)
            {
                var rows = await conn.QueryAsync<(string Hash, byte[] Data)>(
                    "SELECT hash, data FROM tbl_blob WHERE hash IN @take", new { take });
                result.AddRange(rows.Select(r => new StoredBlob(r.Hash, r.Data)));
            }
            if (budgetHit) break;
        }
        return result;
    }

    public async Task<int> SweepUnreferencedAsync(DateTime createdBefore)
    {
        var cutoff = createdBefore.ToUniversalTime().ToString("o");
        using var conn = OpenConnection();

        // Phase 1 (outside the write lock): take a read snapshot of all live references and page
        // through old candidate blobs without blocking concurrent writers. tbl_event is an
        // append-only log keyed by INTEGER PRIMARY KEY AUTOINCREMENT, so capturing highWaterSeq
        // in the same read transaction lets phase 2 re-check only events added afterwards
        // (sequence_num > highWaterSeq) instead of re-scanning the entire log under the write lock.
        //
        // References counted: current bodies, version history, live media rows (a media
        // row points at its ciphertext blob by hash, and unlike an event that reference is not
        // removed by compaction, so the blob survives as long as the media does), and any event
        // payload carrying a ciphertext_sha256 — checked by JSON path rather than by event type, so
        // a future event kind that references a blob is covered without touching this query. Events
        // of a hard-deleted article keep its blobs alive until compaction removes the events.
        // tbl_conflict_version is not consulted: it still stores its ciphertext inline.
        //
        // Step A (docs/design/step-a-spec.md 3.10, 9.6): a sealed event names its blobs in the envelope's clear "b" list
        // (its payload has no ciphertext_sha256), and a blind host's current baseline names the blobs it needs in
        // tbl_baseline_blob. Both keep their blobs, on every host: on a blind host the content-table references are
        // empty after the first adoption, so these two are what holds its blobs.
        long highWaterSeq;
        var candidates = new List<string>();
        await conn.ExecuteAsync("BEGIN DEFERRED;");
        try
        {
            highWaterSeq = await conn.ExecuteScalarAsync<long>(
                "SELECT COALESCE(MAX(sequence_num), 0) FROM tbl_event");

            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (table, column) in ReferencedColumns)
            {
                referenced.UnionWith(await conn.QueryAsync<string>(
                    $"SELECT [{column}] FROM [{table}] WHERE [{column}] IS NOT NULL"));
            }
            referenced.UnionWith(await conn.QueryAsync<string>(
                @"SELECT json_extract(payload, '$.ciphertext_sha256') FROM tbl_event
                  WHERE sequence_num <= @highWaterSeq
                    AND json_extract(payload, '$.ciphertext_sha256') IS NOT NULL",
                new { highWaterSeq }));
            referenced.UnionWith(await conn.QueryAsync<string>(
                @"SELECT b.value FROM tbl_event e, json_each(e.payload, '$.b') b
                  WHERE e.sequence_num <= @highWaterSeq
                    AND e.event_type = 'sealed' AND json_valid(e.payload) AND b.value IS NOT NULL",
                new { highWaterSeq }));

            // Page through candidate blobs older than the grace cutoff so very large orphan sets
            // never pull everything at once or hit bound-parameter limits.
            string? lastHash = null;
            while (true)
            {
                var page = (await conn.QueryAsync<string>(
                    lastHash is null
                        ? "SELECT hash FROM tbl_blob WHERE created_at < @cutoff ORDER BY hash LIMIT @limit"
                        : "SELECT hash FROM tbl_blob WHERE created_at < @cutoff AND hash > @lastHash ORDER BY hash LIMIT @limit",
                    new { cutoff, lastHash, limit = CandidateScanChunk })).ToList();
                if (page.Count == 0) break;
                foreach (var h in page)
                {
                    if (!referenced.Contains(h))
                        candidates.Add(h);
                }
                lastHash = page[^1];
                if (page.Count < CandidateScanChunk) break;
            }

            await conn.ExecuteAsync("COMMIT");
            referenced.Clear();
        }
        catch
        {
            try { await conn.ExecuteAsync("ROLLBACK"); } catch { /* connection may already be out of the transaction */ }
            throw;
        }

        if (candidates.Count == 0)
            return 0;

        BeforeWriteLock?.Invoke();

        // Phase 2 (under BEGIN IMMEDIATE): re-verify only the candidate blobs against live
        // references — including any events appended after highWaterSeq (for example by a
        // concurrent snapshot import that writes old-dated blobs with new references) and any
        // concurrent created_at refresh from StoreOnAsync. Deletes run in InListChunk batches so
        // >50,000 orphans never exceed SQLite's bound-parameter ceiling.
        await conn.ExecuteAsync("BEGIN IMMEDIATE");
        try
        {
            await conn.ExecuteScalarAsync<long?>(SqliteTransactions.ReadSchemaSql);   // see SqliteTransactions
            var lateRefs = new HashSet<string>(StringComparer.Ordinal);
            lateRefs.UnionWith(await conn.QueryAsync<string>(
                @"SELECT json_extract(payload, '$.ciphertext_sha256') FROM tbl_event
                  WHERE sequence_num > @highWaterSeq
                    AND json_extract(payload, '$.ciphertext_sha256') IS NOT NULL",
                new { highWaterSeq }));
            lateRefs.UnionWith(await conn.QueryAsync<string>(
                @"SELECT b.value FROM tbl_event e, json_each(e.payload, '$.b') b
                  WHERE e.sequence_num > @highWaterSeq
                    AND e.event_type = 'sealed' AND json_valid(e.payload) AND b.value IS NOT NULL",
                new { highWaterSeq }));
            // Any table without a dedicated hash index is scanned once into lateRefs; indexed
            // tables are checked per candidate inside DELETE via NOT EXISTS. Both read from
            // ReferencedColumns so adding a new blob-referencing table updates phase 1 and phase 2 together.
            var indexedChecks = new List<string>();
            foreach (var (table, column) in ReferencedColumns)
            {
                if (table == "tbl_media")
                {
                    lateRefs.UnionWith(await conn.QueryAsync<string>(
                        $"SELECT [{column}] FROM [{table}] WHERE [{column}] IS NOT NULL"));
                }
                else
                {
                    indexedChecks.Add(
                        $"AND NOT EXISTS (SELECT 1 FROM [{table}] WHERE [{column}] = tbl_blob.hash)");
                }
            }

            var remaining = lateRefs.Count == 0
                ? candidates
                : candidates.Where(h => !lateRefs.Contains(h)).ToList();

            var deleteSql =
                "DELETE FROM tbl_blob WHERE hash IN @chunk AND created_at < @cutoff\n"
                + string.Join("\n", indexedChecks);
            var swept = 0;
            foreach (var chunk in remaining.Chunk(InListChunk))
            {
                swept += await conn.ExecuteAsync(deleteSql, new { chunk, cutoff });
            }

            await conn.ExecuteAsync("COMMIT");
            return swept;
        }
        catch
        {
            try { await conn.ExecuteAsync("ROLLBACK"); } catch { /* connection may already be out of the transaction */ }
            throw;
        }
    }

    public async Task<(long Count, long Bytes)> GetStatsAsync()
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleAsync<(long Count, long Bytes)>(
            "SELECT COUNT(*), COALESCE(SUM(size), 0) FROM tbl_blob");
    }
}
