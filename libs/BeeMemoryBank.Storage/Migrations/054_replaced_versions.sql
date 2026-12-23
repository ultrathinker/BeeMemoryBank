-- 054_replaced_versions.sql
--
-- 1. tbl_article_version.replaced_kind: a history row written when an edit from another node took the place of this text
--    ('replaced', 'conflict' or 'unknown'); NULL for a row written by a local edit. It travels with the row in snapshots.
-- 2. tbl_article.changed_at: when this node last saw the article change, by its own clock and never going backwards.
--    "updatedAfter" is answered with it, so an article that arrives late is not missed. Node-local: a snapshot does not
--    carry it, the triggers below set it on the importing node.
--    It is written the way the application writes a time (UTC, "yyyy-MM-dd HH:mm:ss" and a fraction without trailing
--    zeros), because it is compared as text with a bound parameter of that form.
-- 3. tbl_article.history_checked: the earlier texts kept for this protected article have been checked on this node and
--    none is readable, so the check after an unlock does not open them again. Node-local: a snapshot does not carry it.

ALTER TABLE tbl_article_version ADD COLUMN replaced_kind TEXT;

ALTER TABLE tbl_article ADD COLUMN changed_at TEXT;

ALTER TABLE tbl_article ADD COLUMN history_checked INTEGER NOT NULL DEFAULT 0;

UPDATE tbl_article SET changed_at = rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', updated_at), '0'), '.');

CREATE INDEX idx_article_changed_at ON tbl_article(changed_at);

CREATE INDEX idx_article_protected_unchecked ON tbl_article(id) WHERE protected = 1 AND history_checked = 0;

CREATE TRIGGER trg_article_changed_ai AFTER INSERT ON tbl_article BEGIN
    UPDATE tbl_article SET changed_at = max(
        rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', 'now'), '0'), '.'),
        coalesce(rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', (SELECT max(changed_at) FROM tbl_article), '+0.001 seconds'), '0'), '.'), ''))
    WHERE rowid = NEW.rowid;
END;

CREATE TRIGGER trg_article_changed_au AFTER UPDATE OF title, tree_path, folder_id, status, lamport_ts, source_node_id ON tbl_article
WHEN NEW.title IS NOT OLD.title OR NEW.tree_path IS NOT OLD.tree_path OR NEW.folder_id IS NOT OLD.folder_id
  OR NEW.status IS NOT OLD.status OR NEW.lamport_ts IS NOT OLD.lamport_ts OR NEW.source_node_id IS NOT OLD.source_node_id
BEGIN
    UPDATE tbl_article SET changed_at = max(
        rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', 'now'), '0'), '.'),
        coalesce(rtrim(rtrim(strftime('%Y-%m-%d %H:%M:%f', (SELECT max(changed_at) FROM tbl_article), '+0.001 seconds'), '0'), '.'), ''))
    WHERE rowid = NEW.rowid;
END;
