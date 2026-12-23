-- 058_media_received.sql
--
-- 1. tbl_media.received_at: when this node got the row. The clean-up of attachments without an article counts its 24 hours
--    from it, not from when the file was made on another node. Local: a snapshot import leaves it to the trigger.
-- 2. tbl_sync_covered_event: ids of content events whose effect this database holds although tbl_event has no row of
--    them: what a join snapshot carried, and what compaction removed from the log. Such an event is not applied again.
-- 3. tbl_media_waiting_link: media_link events not made when they came - the attachment was not here yet, or the author
--    may not publish another node's upload (refused = 1: the file is kept while the article lives).

ALTER TABLE tbl_media ADD COLUMN received_at TEXT;

UPDATE tbl_media SET received_at = COALESCE(strftime('%Y-%m-%d %H:%M:%f', created_at), created_at);

CREATE TRIGGER IF NOT EXISTS trg_media_received AFTER INSERT ON tbl_media WHEN NEW.received_at IS NULL
BEGIN
    UPDATE tbl_media SET received_at = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE rowid = NEW.rowid;
END;

CREATE TABLE IF NOT EXISTS tbl_sync_covered_event (
    event_id TEXT NOT NULL PRIMARY KEY COLLATE NOCASE
) WITHOUT ROWID;

CREATE TABLE IF NOT EXISTS tbl_media_waiting_link (
    media_id       TEXT    NOT NULL COLLATE NOCASE,
    article_id     TEXT    NOT NULL COLLATE NOCASE,
    lamport_ts     INTEGER NOT NULL,
    source_node_id TEXT    NOT NULL COLLATE NOCASE,
    by_admin       INTEGER NOT NULL,
    refused        INTEGER NOT NULL DEFAULT 0,
    noted_at       TEXT    NOT NULL,
    PRIMARY KEY (media_id, article_id, source_node_id)
) WITHOUT ROWID;
