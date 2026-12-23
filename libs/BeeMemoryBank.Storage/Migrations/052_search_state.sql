-- 052_search_state.sql
--
-- What this node's derived search data was built from: the keyword index (memory and local segments) and the vectors. Node-local:
-- it is never part of an event or a snapshot. An article is waiting when it has no row here, or when its version (lamport_ts,
-- source_node_id, remote_version) is not the recorded one, so no writer of an article has to mark anything.
--
--  * indexed_generation: the id of the in-memory index that holds the document. A restart or a rebuild makes a new index, so
--    every older mark stops counting until the warm start has confirmed the document is in the loaded segments.
--  * *_fingerprint: keyed hash (HMAC) of the text the index or the vector was built from. A change of title or tags moves the
--    version but not the text, and then only the mark is moved. The key is the node data key 'search-fingerprint'.
--  * embedded_matrix: created_at of the projection matrix the vectors were computed with.
--  * *_attempts, *_retry_at: a row that fails waits before it is tried again, so it cannot keep the others out of the batch.
--
-- No foreign key to tbl_article: a network restore replaces that table and checks foreign keys.

CREATE TABLE IF NOT EXISTS tbl_search_state (
    article_id              TEXT    NOT NULL PRIMARY KEY COLLATE NOCASE,
    indexed_lamport         INTEGER,
    indexed_source          TEXT,
    indexed_remote_version  INTEGER,
    indexed_fingerprint     BLOB,
    indexed_generation      TEXT,
    index_attempts          INTEGER NOT NULL DEFAULT 0,
    index_retry_at          TEXT,
    embedded_lamport        INTEGER,
    embedded_source         TEXT,
    embedded_remote_version INTEGER,
    embedded_fingerprint    BLOB,
    embedding_model_version TEXT,
    embedded_matrix         TEXT,
    embed_attempts          INTEGER NOT NULL DEFAULT 0,
    embed_retry_at          TEXT
) WITHOUT ROWID;

-- The version columns sit after the vector blob in tbl_article: without this, counting what is waiting reads the whole table.
CREATE INDEX IF NOT EXISTS idx_article_search_version
    ON tbl_article(status, protected, id, lamport_ts, source_node_id, remote_version);

-- The old flags are no longer read or written here. They stay 1, so a node of an older release that receives these rows in a
-- snapshot indexes and embeds them itself.
UPDATE tbl_article SET index_pending = 1, embedding_pending = 1 WHERE index_pending <> 1 OR embedding_pending <> 1;
