-- 055_event_indexes.sql
--
-- Secondary indexes on tbl_event for activity history, recent-by-type filtering,
-- and case-insensitive event lookup by id:
--   1. idx_event_article_seq: serves EventLogRepository.GetByArticleAsync
--      (WHERE COALESCE(local_article_id, article_id) = @articleId ORDER BY sequence_num DESC LIMIT @limit)
--      without scanning the log or sorting in a temp B-tree.
--   2. idx_event_type_seq: serves EventLogRepository.GetRecentAsync with eventType
--      (WHERE COALESCE(local_type, event_type) = @eventType ORDER BY sequence_num DESC LIMIT @limit OFFSET @offset)
--      without scanning the log or sorting in a temp B-tree.
--   3. idx_event_id_nocase: serves EventLogRepository.GetByIdAsync / ExistsAsync
--      (WHERE event_id = @eventId COLLATE NOCASE) regardless of the casing stored by
--      Dapper, raw SqliteParameter Guid bindings, or imported snapshots.

CREATE INDEX IF NOT EXISTS idx_event_article_seq
    ON tbl_event (COALESCE(local_article_id, article_id), sequence_num DESC);

CREATE INDEX IF NOT EXISTS idx_event_type_seq
    ON tbl_event (COALESCE(local_type, event_type), sequence_num DESC);

CREATE INDEX IF NOT EXISTS idx_event_id_nocase
    ON tbl_event (event_id COLLATE NOCASE);
