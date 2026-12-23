using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

public partial class ArticleRepository
{
    private static readonly string IndexBehind =
        "a.status = 'A' AND a.protected = 0 AND NOT " + SearchStateSql.IndexCurrent("a", "s");

    private static readonly string VectorsBehind =
        "a.status = 'A' AND NOT (s.embedding_model_version IS @modelVersion AND " + SearchStateSql.VectorsOfThisVersion("a", "s") + ")";

    private const string StateJoin = "LEFT JOIN tbl_search_state s ON s.article_id = a.id";

    // tbl_article.id holds whatever its writer bound, capitals as a rule; a row that came from elsewhere may have small letters.
    // Both spellings, so that the primary key of tbl_article still serves the lookup (COLLATE NOCASE would not). The state
    // table needs nothing of the kind: its key ignores case.
    private const string ArticleIs = "id IN (lower(@id), upper(@id))";
    private const string ReadArticleIs = "id IN (lower(@Id), upper(@Id))";

    public Task<List<Article>> GetIndexPendingAsync(Guid indexGeneration, int limit) =>
        GetDueAsync(IndexBehind, "index", new { generation = indexGeneration, now = UtcNow(), limit });

    // The ids of the batch first, the rows after: sorting a long backlog must not carry every row's vector along.
    private async Task<List<Article>> GetDueAsync(string behind, string prefix, object parameters)
    {
        var order = $"ORDER BY COALESCE(s.{prefix}_attempts, 0), s.{prefix}_retry_at, a.updated_at DESC, a.id";
        using var conn = OpenConnection();
        var articles = (await conn.QueryAsync<Article>(
            $@"SELECT {SelectCols} {FromClause} {StateJoin}
               WHERE a.id IN (SELECT a.id FROM tbl_article a {StateJoin}
                              WHERE {behind} AND (s.{prefix}_retry_at IS NULL OR s.{prefix}_retry_at <= @now)
                              {order} LIMIT @limit)
               {order}",
            parameters)).ToList();
        return _holder.Scope.FilterArticles(articles);
    }

    public async Task<List<Guid>> GetIndexPendingIdsUnscopedAsync(Guid indexGeneration, int limit)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<Guid>(
            $"SELECT a.id FROM tbl_article a {StateJoin} WHERE {IndexBehind} LIMIT @limit",
            new { generation = indexGeneration, limit })).ToList();
    }

    public async Task<int> CountIndexPendingUnscopedAsync(Guid indexGeneration)
    {
        using var conn = OpenConnection();
        return await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM tbl_article a {StateJoin} WHERE {IndexBehind}",
            new { generation = indexGeneration });
    }

    public async Task<List<Guid>> GetIndexedToRemoveUnscopedAsync(Guid indexGeneration, int limit)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<Guid>(
            @"SELECT s.article_id FROM tbl_search_state s
              LEFT JOIN tbl_article a ON a.id IN (s.article_id, lower(s.article_id), upper(s.article_id))
              WHERE a.id IS NULL OR (s.indexed_generation IS @generation AND (a.status <> 'A' OR a.protected <> 0))
              LIMIT @limit",
            new { generation = indexGeneration, limit })).ToList();
    }

    public async Task ForgetIndexedUnscopedAsync(Guid id)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await conn.ExecuteAsync(
            $"DELETE FROM tbl_search_state WHERE article_id = @id AND NOT EXISTS (SELECT 1 FROM tbl_article WHERE {ArticleIs})",
            new { id }, tx);
        await conn.ExecuteAsync(
            @"UPDATE tbl_search_state SET indexed_lamport = NULL, indexed_source = NULL, indexed_remote_version = NULL,
                     indexed_fingerprint = NULL, indexed_generation = NULL, index_attempts = 0, index_retry_at = NULL
              WHERE article_id = @id",
            new { id }, tx);
        tx.Commit();
    }

    public async Task<byte[]?> GetIndexedFingerprintUnscopedAsync(Guid id, Guid indexGeneration)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<byte[]?>(
            "SELECT indexed_fingerprint FROM tbl_search_state WHERE article_id = @id AND indexed_generation = @generation",
            new { id, generation = indexGeneration });
    }

    public async Task MarkIndexedUnscopedAsync(Article read, Guid indexGeneration, byte[]? fingerprint)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            $@"INSERT INTO tbl_search_state (article_id, indexed_lamport, indexed_source, indexed_remote_version,
                                            indexed_fingerprint, indexed_generation)
              SELECT id, @LamportTs, @SourceNodeId, @RemoteVersion, @fingerprint, @generation FROM tbl_article WHERE {ReadArticleIs}
              ON CONFLICT(article_id) DO UPDATE SET
                  indexed_lamport = excluded.indexed_lamport, indexed_source = excluded.indexed_source,
                  indexed_remote_version = excluded.indexed_remote_version, indexed_fingerprint = excluded.indexed_fingerprint,
                  indexed_generation = excluded.indexed_generation, index_attempts = 0, index_retry_at = NULL",
            new
            {
                read.Id, read.LamportTs, read.SourceNodeId, read.RemoteVersion, fingerprint, generation = indexGeneration
            });
    }

    public Task RecordIndexFailureUnscopedAsync(Guid id) => RecordFailureAsync(id, "index", "indexed_fingerprint");

    public Task RecordEmbeddingFailureUnscopedAsync(Guid id) => RecordFailureAsync(id, "embed", "embedded_fingerprint");

    // A failure also drops the fingerprint: the artifact may be half written, so it is built again whatever the text says.
    private async Task RecordFailureAsync(Guid id, string prefix, string fingerprintColumn)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        var attempts = 1 + await conn.ExecuteScalarAsync<int>(
            $"SELECT COALESCE(MAX({prefix}_attempts), 0) FROM tbl_search_state WHERE article_id = @id", new { id }, tx);
        // 1, 5, 25 minutes, then hourly.
        var retryAt = DateTime.UtcNow.AddMinutes(Math.Min(60, Math.Pow(5, attempts - 1))).ToString("o");
        await conn.ExecuteAsync(
            $@"INSERT INTO tbl_search_state (article_id, {prefix}_attempts, {prefix}_retry_at)
               SELECT id, @attempts, @retryAt FROM tbl_article WHERE {ArticleIs}
               ON CONFLICT(article_id) DO UPDATE SET
                   {prefix}_attempts = excluded.{prefix}_attempts, {prefix}_retry_at = excluded.{prefix}_retry_at,
                   {fingerprintColumn} = NULL",
            new { id, attempts, retryAt }, tx);
        tx.Commit();
    }

    public async Task AdoptIndexedUnscopedAsync(IReadOnlyCollection<Guid> ids, Guid indexGeneration)
    {
        if (ids.Count == 0) return;
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        // The id as tbl_article spells it; a document without an article gets a row too, so that it is found and removed.
        await conn.ExecuteAsync(
            $@"INSERT INTO tbl_search_state (article_id, indexed_generation)
              SELECT COALESCE((SELECT id FROM tbl_article WHERE {ArticleIs}), @id), @generation WHERE true
              ON CONFLICT(article_id) DO UPDATE SET indexed_generation = excluded.indexed_generation",
            ids.Select(id => new { id, generation = indexGeneration }), tx);
        tx.Commit();
    }

    public async Task ResetIndexRetriesUnscopedAsync()
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync("UPDATE tbl_search_state SET index_attempts = 0, index_retry_at = NULL");
    }

    public Task<List<Article>> GetEmbeddingPendingAsync(string modelVersion, int limit) =>
        GetDueAsync(VectorsBehind, "embed", new { modelVersion, now = UtcNow(), limit });

    public async Task<EmbeddedState?> GetEmbeddedStateUnscopedAsync(Guid id)
    {
        using var conn = OpenConnection();
        var row = await conn.QuerySingleOrDefaultAsync<EmbeddedRow>(
            @"SELECT embedded_fingerprint AS Fingerprint, embedding_model_version AS ModelVersion, embedded_matrix AS Matrix
              FROM tbl_search_state WHERE article_id = @id",
            new { id });
        return row is null ? null : new EmbeddedState(row.Fingerprint, row.ModelVersion, row.Matrix);
    }

    public async Task<string?> GetProjectionMatrixStampUnscopedAsync()
    {
        using var conn = OpenConnection();
        return await conn.ExecuteScalarAsync<string?>("SELECT created_at FROM tbl_projection_matrix ORDER BY id DESC LIMIT 1");
    }

    public async Task MarkEmbeddedUnscopedAsync(Article read, string modelVersion, string? matrix, byte[]? fingerprint)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            $@"INSERT INTO tbl_search_state (article_id, embedded_lamport, embedded_source, embedded_remote_version,
                                            embedded_fingerprint, embedding_model_version, embedded_matrix)
              SELECT id, @LamportTs, @SourceNodeId, @RemoteVersion, @fingerprint, @modelVersion, @matrix FROM tbl_article WHERE {ReadArticleIs}
              ON CONFLICT(article_id) DO UPDATE SET
                  embedded_lamport = excluded.embedded_lamport, embedded_source = excluded.embedded_source,
                  embedded_remote_version = excluded.embedded_remote_version, embedded_fingerprint = excluded.embedded_fingerprint,
                  embedding_model_version = excluded.embedding_model_version, embedded_matrix = excluded.embedded_matrix,
                  embed_attempts = 0, embed_retry_at = NULL",
            new { read.Id, read.LamportTs, read.SourceNodeId, read.RemoteVersion, fingerprint, modelVersion, matrix });
    }

    public async Task ClearSearchStateUnscopedAsync()
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync("DELETE FROM tbl_search_state");
    }

    public async Task<WrappedSearchKey?> GetSearchKeyRowAsync()
    {
        using var conn = OpenConnection();
        var row = await conn.QuerySingleOrDefaultAsync<KeyRow>(
            "SELECT wrapped_key AS Wrapped, iv AS Iv FROM tbl_node_data_key WHERE key_name = @name",
            new { name = ISearchStateRepository.FingerprintKeyName });
        return row is null ? null : new WrappedSearchKey(row.Wrapped, row.Iv);
    }

    public async Task SaveSearchKeyRowAsync(WrappedSearchKey key, byte[]? replacing)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            replacing is null
                ? "INSERT OR IGNORE INTO tbl_node_data_key (key_name, wrapped_key, iv, created_at) VALUES (@name, @wrapped, @iv, @now)"
                : "UPDATE tbl_node_data_key SET wrapped_key = @wrapped, iv = @iv, created_at = @now WHERE key_name = @name AND wrapped_key = @replacing",
            new { name = ISearchStateRepository.FingerprintKeyName, wrapped = key.Wrapped, iv = key.Iv, now = UtcNow(), replacing });
    }

    private sealed class EmbeddedRow
    {
        public byte[]? Fingerprint { get; set; }
        public string? ModelVersion { get; set; }
        public string? Matrix { get; set; }
    }

    private sealed class KeyRow
    {
        public byte[] Wrapped { get; set; } = null!;
        public byte[] Iv { get; set; } = null!;
    }
}
