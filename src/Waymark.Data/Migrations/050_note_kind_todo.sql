-- A note may now be of kind 'todo': something still to build or do. It is open while the note is active and done once the note is retired.
-- A CHECK constraint of a STRICT table cannot be altered, so the table is created again with the extra kind. Notes are the owner's and the models' own
-- words: every row is copied across with its id, so revisions (replaces_id), the full-text rows (note_fts.rowid = notes.id), the embeddings and the
-- open repairs keep pointing at the same notes.
-- The new table refers to itself by its temporary name: a reference to the old table would be set to NULL by ON DELETE SET NULL when that table is
-- dropped. The rename below rewrites the reference to 'notes'.
-- The trigger on feature_maps names the notes table; while that name is gone the rename would refuse it, so it is dropped first and made again last.
DROP TRIGGER trg_feature_maps_detach_notes;

CREATE TABLE notes_new (
    id               INTEGER PRIMARY KEY,
    workspace_id     INTEGER NOT NULL REFERENCES workspaces (id) ON DELETE CASCADE,
    map_id           INTEGER NULL REFERENCES feature_maps (id) ON DELETE SET NULL,
    step_spec        TEXT    NULL COLLATE NOCASE,
    about            TEXT    NULL COLLATE NOCASE,
    detached_from    TEXT    NULL,
    kind             TEXT    NOT NULL DEFAULT 'note' CHECK (kind IN ('note', 'why', 'gotcha', 'convention', 'decision', 'howto', 'todo')),
    body             TEXT    NOT NULL CHECK (length(body) BETWEEN 1 AND 1200),
    content_hash     TEXT    NOT NULL,
    author_kind      TEXT    NOT NULL CHECK (author_kind IN ('human', 'claude-client', 'internal-model')),
    author_id        TEXT    NOT NULL,
    code_hash        TEXT    NULL,
    flow_version     INTEGER NULL,
    confirmed_utc    TEXT    NULL,
    replaces_id      INTEGER NULL REFERENCES notes_new (id) ON DELETE SET NULL,
    superseded_utc   TEXT    NULL,
    retired_utc      TEXT    NULL,
    retired_by       TEXT    NULL,
    pinned           INTEGER NOT NULL DEFAULT 0 CHECK (pinned IN (0, 1)),
    created_utc      TEXT    NOT NULL,
    updated_utc      TEXT    NOT NULL,
    last_used_utc    TEXT    NULL,
    title            TEXT    NOT NULL DEFAULT '' CHECK (length(title) <= 80),
    CHECK (step_spec IS NULL OR map_id IS NOT NULL OR detached_from IS NOT NULL),
    CHECK (about IS NULL OR map_id IS NULL)
) STRICT;

-- In id order, so a revision is copied after the row it replaces.
INSERT INTO notes_new (
    id, workspace_id, map_id, step_spec, about, detached_from, kind, body, content_hash, author_kind, author_id, code_hash, flow_version, confirmed_utc,
    replaces_id, superseded_utc, retired_utc, retired_by, pinned, created_utc, updated_utc, last_used_utc, title)
SELECT
    id, workspace_id, map_id, step_spec, about, detached_from, kind, body, content_hash, author_kind, author_id, code_hash, flow_version, confirmed_utc,
    replaces_id, superseded_utc, retired_utc, retired_by, pinned, created_utc, updated_utc, last_used_utc, title
FROM notes
ORDER BY id;

-- Dropping the table drops its indexes and its own trigger with it; the full-text rows are kept, because a dropped table fires no trigger.
DROP TABLE notes;
ALTER TABLE notes_new RENAME TO notes;

CREATE INDEX ix_notes_anchor ON notes (workspace_id, map_id, step_spec) WHERE retired_utc IS NULL AND superseded_utc IS NULL;
CREATE INDEX ix_notes_pinned ON notes (workspace_id) WHERE pinned = 1 AND retired_utc IS NULL AND superseded_utc IS NULL;
CREATE INDEX ix_notes_about ON notes (about) WHERE about IS NOT NULL;
CREATE INDEX ix_notes_replaces ON notes (replaces_id) WHERE replaces_id IS NOT NULL;
CREATE INDEX ix_notes_map ON notes (map_id) WHERE map_id IS NOT NULL;
-- The open todos of a workspace, which its guide lists.
CREATE INDEX ix_notes_todo ON notes (workspace_id) WHERE kind = 'todo' AND retired_utc IS NULL AND superseded_utc IS NULL;

-- BEFORE, so the flow's row is still there to read its name; ON DELETE SET NULL then clears map_id.
CREATE TRIGGER trg_feature_maps_detach_notes
BEFORE DELETE ON feature_maps
BEGIN
    UPDATE notes SET detached_from = OLD.name WHERE map_id = OLD.id;
END;

CREATE TRIGGER trg_notes_fts_delete
AFTER DELETE ON notes
BEGIN
    DELETE FROM note_fts WHERE rowid = OLD.id;
END;
