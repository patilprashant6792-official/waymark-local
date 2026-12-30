-- The trail of the Agents page: which piece of agent work ended after which, how far the owner has read, and the points agents left for them.
-- Only new objects, each IF NOT EXISTS, so running it again changes nothing.

-- One row per ended task, numbered in the order the endings were written. finished_utc cannot say "after this one": it is taken before the write,
-- so two agents that end together can be stored the other way round, and a clock can go back. AUTOINCREMENT: a number is never used again.
CREATE TABLE IF NOT EXISTS agent_trail (
    no       INTEGER PRIMARY KEY AUTOINCREMENT,
    task_id  INTEGER NOT NULL UNIQUE REFERENCES agent_tasks (id) ON DELETE CASCADE,
    quiet    INTEGER NOT NULL DEFAULT 0 CHECK (quiet IN (0, 1))
) STRICT;

-- What an agent could not settle itself. A point outlives its run (task_id becomes NULL when the run is pruned) and ends with its agent.
CREATE TABLE IF NOT EXISTS agent_points (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id        INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    workspace       TEXT    NOT NULL DEFAULT '',
    task_id         INTEGER REFERENCES agent_tasks (id) ON DELETE SET NULL,
    text            TEXT    NOT NULL CHECK (length(text) BETWEEN 1 AND 1000),
    text_key        TEXT    NOT NULL,
    status          TEXT    NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'answered', 'settled')),
    answer          TEXT,
    answer_task_id  INTEGER,
    created_utc     TEXT    NOT NULL,
    seen_utc        TEXT    NOT NULL,
    settled_utc     TEXT
) STRICT;

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_points_text ON agent_points (agent_id, workspace, text_key);
CREATE INDEX IF NOT EXISTS ix_agent_points_open ON agent_points (seen_utc DESC, id DESC) WHERE status = 'open';
CREATE INDEX IF NOT EXISTS ix_agent_points_task ON agent_points (task_id) WHERE task_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_agent_points_answer ON agent_points (answer_task_id) WHERE answer_task_id IS NOT NULL;

-- How far the owner has read: one row, one owner.
CREATE TABLE IF NOT EXISTS agent_trail_place (
    id           INTEGER PRIMARY KEY CHECK (id = 1),
    no           INTEGER NOT NULL,
    at_utc       TEXT    NOT NULL,
    previous_no  INTEGER,
    previous_utc TEXT
) STRICT;

-- The work already there takes its place too. Quiet by the strict rule only: it started by itself, no call failed and nothing but reading was done.
INSERT OR IGNORE INTO agent_trail (task_id, quiet)
SELECT t.id,
       t.status = 'succeeded' AND t.source IN ('schedule', 'event') AND NOT EXISTS (
           SELECT 1 FROM agent_task_steps s WHERE s.task_id = t.id
           AND (s.is_error = 1 OR (s.kind = 'toolcall' AND s.tool NOT GLOB 'code_*' AND s.tool NOT GLOB 'pkg_*' AND s.tool NOT IN ('memory_recall', 'waymark_guide'))))
FROM agent_tasks t
WHERE t.status IN ('succeeded', 'failed', 'cancelled')
ORDER BY COALESCE(t.finished_utc, t.created_utc), t.id;

-- Every way a task can end (done, failed, cancelled while queued, failed after a second crash) passes here, also ways added later.
CREATE TRIGGER IF NOT EXISTS trg_agent_tasks_ended
AFTER UPDATE OF status ON agent_tasks
WHEN NEW.status IN ('succeeded', 'failed', 'cancelled') AND OLD.status IN ('queued', 'running')
BEGIN
    INSERT INTO agent_trail (task_id) VALUES (NEW.id);
    UPDATE agent_points
    SET status = CASE WHEN NEW.status = 'succeeded' THEN 'settled' ELSE 'open' END,
        settled_utc = CASE WHEN NEW.status = 'succeeded' THEN NEW.finished_utc END
    WHERE answer_task_id = NEW.id AND status = 'answered';
END;
