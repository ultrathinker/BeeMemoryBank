-- 059_name_operation_versions.sql
--
-- Folder and tag names are changed by operations that reach nodes in any order. This keeps what is needed to reach the same
-- result in every order. The three tables travel in snapshots, so a node that joins knows the history too.
--
-- 1. tbl_name_operation: one row per operation on a name, with the version it was made at (lamport_ts, source_node_id).
--    Folders: subject is the path the author saw and folder_id the author's id; a rename keeps the new path in target and
--    which of rename and move it was in how; a folder_row is a folder row as it stood when it was taken into the history.
--    Tags are identified by name: subject is the name with ASCII letters lower-cased (the comparison the tag index makes),
--    target the new name as written. tag_use keeps, per name, the newest article write that used it.
-- 2. tbl_article_tag_origin: the tags of an article as its newest write named them, at that write's version. The links in
--    tbl_article_concept_tag are these names taken through the operations made after that write. No rows for an article
--    means its links are the names as written.
-- 3. tbl_folder_use: every article write (kind 0), and every deletion that names the folder it saw (kind 1), as its author
--    saw the folder. The rows of tbl_folder and the folder of every article are computed from these and the operations.
--    shaped marks the writes the folders cannot be computed without: those that made one, or gave an id something names.

CREATE TABLE tbl_name_operation (
    kind           TEXT    NOT NULL,
    subject        TEXT    NOT NULL,
    target         TEXT,
    folder_id      TEXT,
    lamport_ts     INTEGER NOT NULL,
    source_node_id TEXT    NOT NULL DEFAULT '',
    how            TEXT,
    folder_key     TEXT,
    deleted        INTEGER NOT NULL DEFAULT 0
);

CREATE UNIQUE INDEX idx_name_operation ON tbl_name_operation (kind, subject, lamport_ts, source_node_id, ifnull(folder_id, ''), deleted);
CREATE INDEX idx_name_operation_folder ON tbl_name_operation (folder_id, kind);

CREATE TABLE tbl_article_tag_origin (
    article_id     TEXT    NOT NULL REFERENCES tbl_article(id) ON DELETE CASCADE,
    name           TEXT    NOT NULL,
    lamport_ts     INTEGER NOT NULL,
    source_node_id TEXT    NOT NULL DEFAULT '',
    PRIMARY KEY (article_id, name)
);

CREATE TABLE tbl_folder_use (
    kind             INTEGER NOT NULL,
    article_id       TEXT,
    folder_id        TEXT,
    folder_key       TEXT,
    path             TEXT    NOT NULL,
    folder_base_ts   INTEGER,
    folder_base_node TEXT,
    lamport_ts       INTEGER NOT NULL,
    source_node_id   TEXT    NOT NULL DEFAULT '',
    shaped           INTEGER NOT NULL DEFAULT 0
);

CREATE UNIQUE INDEX idx_folder_use ON tbl_folder_use (ifnull(article_id, ''), lamport_ts, source_node_id, kind);
CREATE INDEX idx_folder_use_version ON tbl_folder_use (lamport_ts, source_node_id);
CREATE INDEX idx_folder_use_shaped ON tbl_folder_use (shaped) WHERE shaped = 1;
CREATE INDEX idx_folder_use_article ON tbl_folder_use (lower(article_id));

-- 4. tbl_article.text_lamport_ts, text_source_node_id: the version of the write the row's title and text came from. For a live
--    article it is the row's version; a deletion changes the row's version and leaves these, so that an edit that lost to the
--    deletion but is newer than what the trash shows still replaces it, on every node alike.
ALTER TABLE tbl_article ADD COLUMN text_lamport_ts INTEGER;
ALTER TABLE tbl_article ADD COLUMN text_source_node_id TEXT;

UPDATE tbl_article SET text_lamport_ts = lamport_ts, text_source_node_id = source_node_id WHERE status = 'A';

CREATE TRIGGER trg_article_text_ai AFTER INSERT ON tbl_article WHEN NEW.status = 'A' BEGIN
    UPDATE tbl_article SET text_lamport_ts = NEW.lamport_ts, text_source_node_id = NEW.source_node_id WHERE rowid = NEW.rowid;
END;

CREATE TRIGGER trg_article_text_au AFTER UPDATE OF lamport_ts, source_node_id, status ON tbl_article WHEN NEW.status = 'A' BEGIN
    UPDATE tbl_article SET text_lamport_ts = NEW.lamport_ts, text_source_node_id = NEW.source_node_id WHERE rowid = NEW.rowid;
END;

-- 5. The trash. A trashed article keeps the path it had when it was deleted (tree_path) and the id of its folder
--    (trash_folder_id), and no longer hangs on that folder: nothing done to folders moves it. Who may see its title is
--    decided when it is read: by the rights of that folder while it stands, else only by someone who sees the whole bank.
--    The deletion mark keeps the same two, for an article whose text arrives after its deletion.
ALTER TABLE tbl_article ADD COLUMN trash_folder_id TEXT;
ALTER TABLE tbl_tombstone ADD COLUMN folder_id TEXT;
ALTER TABLE tbl_tombstone ADD COLUMN tree_path TEXT;

UPDATE tbl_article SET trash_folder_id = folder_id, folder_id = NULL WHERE status = 'D' AND folder_id IS NOT NULL;

CREATE TRIGGER trg_article_trash_ai AFTER INSERT ON tbl_article WHEN NEW.status = 'D' AND NEW.folder_id IS NOT NULL BEGIN
    UPDATE tbl_article SET trash_folder_id = NEW.folder_id, folder_id = NULL WHERE rowid = NEW.rowid;
END;

CREATE TRIGGER trg_article_trash_au AFTER UPDATE OF status, folder_id ON tbl_article
WHEN NEW.status = 'D' AND NEW.folder_id IS NOT NULL BEGIN
    UPDATE tbl_article SET trash_folder_id = NEW.folder_id, folder_id = NULL WHERE rowid = NEW.rowid;
END;

CREATE TRIGGER trg_article_trash_revived AFTER UPDATE OF status ON tbl_article
WHEN NEW.status = 'A' AND NEW.trash_folder_id IS NOT NULL BEGIN
    UPDATE tbl_article SET trash_folder_id = NULL WHERE rowid = NEW.rowid;
END;
