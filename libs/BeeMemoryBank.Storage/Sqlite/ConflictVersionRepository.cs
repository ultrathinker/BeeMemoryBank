using System.Data;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

public class ConflictVersionRepository(DbConnectionFactory factory) : BaseRepository(factory), IConflictVersionRepository
{
    /// <summary>The history an article keeps, local edits and replaced texts together.</summary>
    private const int HistoryLimit = 50;

    private const string SelectCols = @"
        id              AS Id,
        article_id      AS ArticleId,
        source_node_id  AS SourceNodeId,
        lamport_ts      AS LamportTs,
        ciphertext      AS Ciphertext,
        iv              AS IV,
        encrypted_dek   AS EncryptedDek,
        dek_iv          AS DekIV,
        created_at      AS CreatedAt,
        expires_at      AS ExpiresAt";

    public async Task CreateAsync(ConflictVersion conflict, IDbTransaction? transaction = null)
    {
        const string sql = @"INSERT INTO tbl_conflict_version
              (id, article_id, source_node_id, lamport_ts, ciphertext, iv, encrypted_dek, dek_iv, metadata_json, created_at, expires_at)
              VALUES (@Id, @ArticleId, @SourceNodeId, @LamportTs, @Ciphertext, @IV, @EncryptedDek, @DekIV, @MetadataJson, @CreatedAt, @ExpiresAt)";
        if (transaction != null)
        {
            await transaction.Connection!.ExecuteAsync(sql, conflict, transaction);
            return;
        }
        using var conn = OpenConnection();
        await conn.ExecuteAsync(sql, conflict);
    }

    public async Task<List<ConflictVersion>> GetByArticleIdAsync(Guid articleId)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<ConflictVersion>(
            $"SELECT {SelectCols} FROM tbl_conflict_version WHERE article_id = @articleId ORDER BY lamport_ts DESC",
            new { articleId })).ToList();
    }

    public async Task<bool> ExistsVersionAsync(Guid articleId, long lamportTs, Guid sourceNodeId)
    {
        using var conn = OpenConnection();
        // NOCASE: a row brought by a snapshot may spell the node's id in the other case.
        return await conn.ExecuteScalarAsync<bool>(
            @"SELECT EXISTS(SELECT 1 FROM tbl_conflict_version
              WHERE article_id = @articleId AND lamport_ts = @lamportTs AND source_node_id = @sourceNodeId COLLATE NOCASE)",
            new { articleId, lamportTs, sourceNodeId });
    }

    public async Task<int> DeleteExpiredAsync(DateTime now)
    {
        using var conn = OpenConnection();
        return await conn.ExecuteAsync(
            "DELETE FROM tbl_conflict_version WHERE expires_at < @now",
            new { now });
    }

    public async Task AddReplacedTextAsync(ReplacedText text, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        // Blob first, same transaction - see ArticleBodyRepository.UpsertAsync. The bytes are usually stored already
        // (they were the article's body), so the row costs no second copy of the text.
        var hash = await BlobRepository.StoreOnAsync(conn, transaction, text.Ciphertext);
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_article_version
              (id, article_id, version_number, title, tree_path, ciphertext_hash, iv, encrypted_dek, dek_iv, updated_by, created_at, replaced_kind)
              VALUES (@Id, @ArticleId,
                      (SELECT COALESCE(MAX(version_number), 0) + 1 FROM tbl_article_version WHERE article_id = @ArticleId),
                      @Title, @TreePath, @Hash, @IV, @EncryptedDek, @DekIV, @UpdatedBy,
                      COALESCE(@CreatedAt, (SELECT changed_at FROM tbl_article WHERE id = @ArticleId)), @Kind)",
            new
            {
                Id = Guid.NewGuid(), text.ArticleId, text.Title, text.TreePath, Hash = hash,
                text.IV, text.EncryptedDek, text.DekIV, text.UpdatedBy, text.CreatedAt, text.Kind
            }, transaction);
        await conn.ExecuteAsync(
            @"DELETE FROM tbl_article_version
              WHERE article_id = @ArticleId AND version_number NOT IN (
                  SELECT version_number FROM tbl_article_version WHERE article_id = @ArticleId
                  ORDER BY version_number DESC LIMIT @HistoryLimit)",
            new { text.ArticleId, HistoryLimit }, transaction);
    }

    public async Task PurgeHistoryAsync(Guid articleId, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        await conn.ExecuteAsync("DELETE FROM tbl_article_version WHERE article_id = @articleId", new { articleId }, transaction);
        await conn.ExecuteAsync("DELETE FROM tbl_conflict_version WHERE article_id = @articleId", new { articleId }, transaction);
    }

    public async Task<List<Guid>> ListProtectedToCheckAsync(int limit)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<Guid>(
            "SELECT id FROM tbl_article WHERE protected = 1 AND history_checked = 0 LIMIT @limit", new { limit })).ToList();
    }

    public async Task<List<HistoryBody>> ListHistoryAsync(Guid articleId)
    {
        using var conn = OpenConnection();
        var rows = await conn.QueryAsync<HistoryRow>(
            @"SELECT v.id AS RowId, 0 AS IsConflictCopy, v.article_id AS ArticleId, bl.data AS Ciphertext,
                     v.iv AS IV, v.encrypted_dek AS EncryptedDek, v.dek_iv AS DekIV
                FROM tbl_article_version v
                JOIN tbl_blob bl ON bl.hash = v.ciphertext_hash
               WHERE v.article_id = @articleId
              UNION ALL
              SELECT c.id, 1, c.article_id, c.ciphertext, c.iv, c.encrypted_dek, c.dek_iv
                FROM tbl_conflict_version c
               WHERE c.article_id = @articleId",
            new { articleId });
        return rows.Select(r => new HistoryBody(r.RowId, r.IsConflictCopy != 0, r.ArticleId, r.Ciphertext, r.IV, r.EncryptedDek, r.DekIV)).ToList();
    }

    public async Task MarkHistoryCheckedAsync(Guid articleId)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync("UPDATE tbl_article SET history_checked = 1 WHERE id = @articleId", new { articleId });
    }

    public async Task DeleteHistoryBodyAsync(HistoryBody body)
    {
        using var conn = OpenConnection();
        var table = body.IsConflictCopy ? "tbl_conflict_version" : "tbl_article_version";
        await conn.ExecuteAsync($"DELETE FROM {table} WHERE id = @RowId", new { body.RowId });
    }

    private sealed class HistoryRow
    {
        public Guid RowId { get; set; }
        public long IsConflictCopy { get; set; }
        public Guid ArticleId { get; set; }
        public byte[] Ciphertext { get; set; } = [];
        public byte[] IV { get; set; } = [];
        public byte[] EncryptedDek { get; set; } = [];
        public byte[] DekIV { get; set; } = [];
    }
}
