-- A workspace rule may now unblock one file or folder by its path (UnblockPath), lifting every built-in block on it but .git and .ssh.
-- A CHECK constraint of a STRICT table cannot be altered, so the table is created again with the extra kind. Unlike the code index, these rules are
-- the owner's own data: every row is copied across with its id, so audit entries and open admin pages keep pointing at the same rules.
CREATE TABLE workspace_access_rules_new (
    id           INTEGER PRIMARY KEY,
    workspace_id INTEGER NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
    kind         TEXT    NOT NULL CHECK (kind IN ('BlockFolder', 'BlockFileName', 'BlockKeyword', 'AllowExtension', 'UnblockFolder', 'UnblockPath')),
    pattern      TEXT    NOT NULL COLLATE NOCASE,
    note         TEXT    NOT NULL DEFAULT '',
    enabled      INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1)),
    created_utc  TEXT    NOT NULL
) STRICT;

INSERT INTO workspace_access_rules_new (id, workspace_id, kind, pattern, note, enabled, created_utc)
SELECT id, workspace_id, kind, pattern, note, enabled, created_utc FROM workspace_access_rules;

DROP TABLE workspace_access_rules;
ALTER TABLE workspace_access_rules_new RENAME TO workspace_access_rules;

CREATE UNIQUE INDEX ux_workspace_access_rules ON workspace_access_rules (workspace_id, kind, pattern);
