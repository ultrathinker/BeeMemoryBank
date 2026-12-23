-- 053_access_mode.sql
--
-- What a person may see is said outright, not read off the number of rule rows:
--   access_mode 'all'    the whole vault, less what deny rules hide;
--   access_mode 'listed' only what an allow rule lists, and nothing when there is none.
-- A person is restricted when their role OR their own row says 'listed', so losing a rule never widens access.
-- '' is read as 'listed' (no CHECK: it would change the structure the baseline is compared with).
--
-- Mapping of an existing database, so that nobody's access changes:
--   role: 'closed' -> listed; 'open' with an allow rule -> listed; 'open' without -> all.
--   user: with an allow rule of their own -> listed; without -> all.
-- tbl_role.base_policy follows access_mode from now on.
--
-- A rule that loses its folder row (a permanent deletion) keeps the folder's path in a table of its own and goes on
-- applying to that path: a deny forbids it, a read-only mark forbids writing to it. Such a row never grants anything.
-- folder_id is the folder the rule was on. follows_id names a folder made again at that path: a read-only mark carried
-- for it moves with it when it is renamed.
--
-- Additive: two columns, two tables, two triggers. Run again (a ledger rolled back), the ALTERs and CREATEs are skipped
-- and the UPDATEs touch only rows that were not mapped yet.

ALTER TABLE tbl_user ADD COLUMN access_mode TEXT NOT NULL DEFAULT '';
ALTER TABLE tbl_role ADD COLUMN access_mode TEXT NOT NULL DEFAULT '';

UPDATE tbl_role SET access_mode = CASE
        WHEN base_policy = 'open' AND NOT EXISTS (
            SELECT 1 FROM tbl_role_folder_acl_entry e WHERE e.role_name = tbl_role.name AND e.effect = 'allow') THEN 'all'
        ELSE 'listed' END
 WHERE access_mode = '';

UPDATE tbl_role SET base_policy = CASE access_mode WHEN 'all' THEN 'open' ELSE 'closed' END WHERE access_mode <> '';

UPDATE tbl_user SET access_mode = CASE
        WHEN EXISTS (SELECT 1 FROM tbl_folder_acl_entry e WHERE e.user_id = tbl_user.id AND e.effect = 'allow') THEN 'listed'
        ELSE 'all' END
 WHERE access_mode = '';

CREATE TABLE tbl_folder_acl_path (
    user_id      INTEGER NOT NULL REFERENCES tbl_user(id) ON DELETE CASCADE,
    folder_id    TEXT    NOT NULL,
    follows_id   TEXT    NOT NULL DEFAULT '',
    folder_path  TEXT    NOT NULL,
    effect       TEXT    NOT NULL CHECK(effect IN ('allow', 'deny')),
    is_read_only INTEGER NOT NULL DEFAULT 0,
    created_at   TEXT    NOT NULL,
    PRIMARY KEY(user_id, folder_id, effect, follows_id, folder_path)
);

CREATE TABLE tbl_role_folder_acl_path (
    role_name    TEXT    NOT NULL COLLATE NOCASE REFERENCES tbl_role(name) ON DELETE CASCADE ON UPDATE CASCADE,
    folder_id    TEXT    NOT NULL,
    follows_id   TEXT    NOT NULL DEFAULT '',
    folder_path  TEXT    NOT NULL,
    effect       TEXT    NOT NULL CHECK(effect IN ('allow', 'deny')),
    is_read_only INTEGER NOT NULL DEFAULT 0,
    created_at   TEXT    NOT NULL,
    PRIMARY KEY(role_name, folder_id, effect, follows_id, folder_path)
);

-- The first allow rule is what makes a person or a role 'listed', whoever writes it and in the same transaction.
CREATE TRIGGER trg_access_user_allow AFTER INSERT ON tbl_folder_acl_entry
WHEN NEW.effect = 'allow'
BEGIN
    UPDATE tbl_user SET access_mode = 'listed' WHERE id = NEW.user_id;
END;

CREATE TRIGGER trg_access_role_allow AFTER INSERT ON tbl_role_folder_acl_entry
WHEN NEW.effect = 'allow' AND NEW.role_name <> 'superadmin' COLLATE NOCASE
BEGIN
    UPDATE tbl_role SET access_mode = 'listed', base_policy = 'closed' WHERE name = NEW.role_name;
END;
