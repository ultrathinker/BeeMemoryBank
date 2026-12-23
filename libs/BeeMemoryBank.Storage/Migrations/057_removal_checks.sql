-- 057_removal_checks.sql
--
-- What the removal of a superadmin checks and remembers. All of it is local to the node; nothing here replicates.
--
-- 1. tbl_removal_check: the word of an administrator, entered on the node that drives a removal, that a shared server is clean, with the identity
--    key fingerprint read on that server. The new master key is not sealed to a server whose key differs from it.
-- 2. tbl_user.password_set_by / password_set_at: who set the password of an account last - the person id of an administrator, '' when the person
--    set it themselves, and no time at all for an account not touched since. Kept with the account, unlike the audit log, which is pruned.
-- 3. tbl_recovery_box_covered: device recovery boxes retired with the proof that the covering box was made from the same password. One retired
--    without it (by an earlier release) is made again when its owner next signs in.
--
-- 4. tbl_node_key_history.reason: why a node's identity key was changed, as its rotation said. The event that says it goes with a compaction; the
--    row stays. Local: not signed, and a snapshot or package does not give it to another node.
-- 5. tbl_recovery_box_pending_retire.same_door: a retirement waiting for its covering box was queued with the proof of one password. One queued by
--    an earlier release carries none and is not obeyed.
--
-- Additive: two tables, four columns.

CREATE TABLE IF NOT EXISTS tbl_removal_check (
    process_id   TEXT NOT NULL,
    node_id      TEXT NOT NULL,
    fingerprint  TEXT NOT NULL,
    confirmed_by TEXT NOT NULL,
    confirmed_at TEXT NOT NULL,
    PRIMARY KEY (process_id, node_id)
);

ALTER TABLE tbl_user ADD COLUMN password_set_by TEXT NOT NULL DEFAULT '';
ALTER TABLE tbl_user ADD COLUMN password_set_at TEXT;

CREATE TABLE IF NOT EXISTS tbl_recovery_box_covered (
    box_id TEXT NOT NULL PRIMARY KEY
);

ALTER TABLE tbl_node_key_history ADD COLUMN reason TEXT;
ALTER TABLE tbl_recovery_box_pending_retire ADD COLUMN same_door INTEGER NOT NULL DEFAULT 0;
