-- Conversations: an agent of kind 'conversation' keeps what was said and read, so whoever asked can ask more. Each turn is an ordinary task; the
-- thread holds what the next turn starts from. history is the messages as JSON, encrypted by Waymark, and NULL until a turn has ended.
-- AUTOINCREMENT: ids are never used again, because a task keeps its thread_id (a plain number, like its parent) after the thread is deleted.
-- The table and the indexes are safe to run again; the added columns are not (ALTER TABLE ADD COLUMN), as for every migration that adds one.
CREATE TABLE IF NOT EXISTS agent_threads (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id       INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    workspace      TEXT,
    opened_by      TEXT,
    turns          INTEGER NOT NULL DEFAULT 0 CHECK (turns >= 0),
    saved_turn     INTEGER NOT NULL DEFAULT 0 CHECK (saved_turn BETWEEN 0 AND turns),
    history        TEXT,
    created_utc    TEXT    NOT NULL,
    last_used_utc  TEXT    NOT NULL
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_threads_agent ON agent_threads (agent_id);
CREATE INDEX IF NOT EXISTS ix_agent_threads_used ON agent_threads (last_used_utc);

ALTER TABLE agents ADD COLUMN kind TEXT NOT NULL DEFAULT 'task' CHECK (kind IN ('task', 'conversation'));

ALTER TABLE agent_tasks ADD COLUMN thread_id INTEGER;
ALTER TABLE agent_tasks ADD COLUMN thread_turn INTEGER NOT NULL DEFAULT 0;

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_tasks_thread_turn ON agent_tasks (thread_id, thread_turn) WHERE thread_id IS NOT NULL;

-- One turn at a time: a second question waits until the first is answered.
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_tasks_thread_open ON agent_tasks (thread_id) WHERE thread_id IS NOT NULL AND status IN ('queued', 'running');
