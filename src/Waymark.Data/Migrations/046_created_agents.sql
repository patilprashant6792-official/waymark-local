-- Agents that Claude (or an agent the owner allows) creates: who made an agent, how long a temporary one may be idle before it is deleted, and
-- which agents may create others. With it: numbers that are never used again, the requests that wait for the owner, and earlier settings.

ALTER TABLE agents ADD COLUMN made_by TEXT;
ALTER TABLE agents ADD COLUMN made_by_agent_id INTEGER;

-- Set for a temporary agent only: it is deleted this many minutes after its last work ended. NULL: the agent stays.
ALTER TABLE agents ADD COLUMN idle_minutes INTEGER CHECK (idle_minutes IS NULL OR idle_minutes BETWEEN 5 AND 60);
ALTER TABLE agents ADD COLUMN may_create INTEGER NOT NULL DEFAULT 0 CHECK (may_create IN (0, 1));

CREATE INDEX IF NOT EXISTS ix_agents_temporary ON agents (id) WHERE idle_minutes IS NOT NULL;

-- The ids of agents and tasks are plain row ids, which SQLite hands out again after the highest one is deleted. Temporary agents are deleted all the
-- time, and an id kept elsewhere (whom an agent may call, a task's parent, an audit row) must never come to mean another agent or task.
CREATE TABLE IF NOT EXISTS agent_id_floors (
    name    TEXT PRIMARY KEY CHECK (name IN ('agents', 'agent_tasks')),
    last_id INTEGER NOT NULL
) STRICT;

INSERT OR IGNORE INTO agent_id_floors (name, last_id) VALUES
    ('agents', MAX(
        COALESCE((SELECT MAX(id) FROM agents), 0),
        COALESCE((SELECT MAX(CAST(d.value AS INTEGER)) FROM agents a, json_each(CASE WHEN json_valid(a.delegates_json) THEN a.delegates_json ELSE '[]' END) d), 0))),
    ('agent_tasks', MAX(
        COALESCE((SELECT MAX(id) FROM agent_tasks), 0),
        COALESCE((SELECT MAX(parent_task_id) FROM agent_tasks), 0),
        COALESCE((SELECT MAX(answer_task_id) FROM agent_points), 0),
        COALESCE((SELECT MAX(agent_task_id) FROM audit_entries), 0)));

CREATE TRIGGER IF NOT EXISTS trg_agents_floor
AFTER INSERT ON agents
BEGIN
    UPDATE agent_id_floors SET last_id = NEW.id WHERE name = 'agents' AND last_id < NEW.id;
END;

CREATE TRIGGER IF NOT EXISTS trg_agent_tasks_floor
AFTER INSERT ON agent_tasks
BEGIN
    UPDATE agent_id_floors SET last_id = NEW.id WHERE name = 'agent_tasks' AND last_id < NEW.id;
END;

-- Agents deleted before this migration are still named in lists of agents to call.
UPDATE agents
SET delegates_json = (SELECT json_group_array(d.value) FROM json_each(agents.delegates_json) d WHERE d.value IN (SELECT k.id FROM agents k))
WHERE json_valid(delegates_json)
  AND EXISTS (
      SELECT 1 FROM json_each(CASE WHEN json_valid(agents.delegates_json) THEN agents.delegates_json ELSE '[]' END) d
      WHERE d.value NOT IN (SELECT k.id FROM agents k));

-- What temporary agents of a day spent that are gone by now: only a day and a number, so that deleting them does not empty their shared budget.
CREATE TABLE IF NOT EXISTS agent_temporary_usage (
    day    TEXT PRIMARY KEY,
    tokens INTEGER NOT NULL
) STRICT;

CREATE TRIGGER IF NOT EXISTS trg_agents_temporary_usage
BEFORE DELETE ON agents
WHEN OLD.idle_minutes IS NOT NULL
BEGIN
    INSERT OR IGNORE INTO agent_temporary_usage (day, tokens)
    SELECT DISTINCT substr(t.started_utc, 1, 10), 0 FROM agent_tasks t WHERE t.agent_id = OLD.id AND t.started_utc IS NOT NULL;
    UPDATE agent_temporary_usage
    SET tokens = tokens + (
        SELECT COALESCE(SUM(t.input_tokens + t.output_tokens + t.cache_write_tokens), 0) FROM agent_tasks t
        WHERE t.agent_id = OLD.id AND substr(t.started_utc, 1, 10) = agent_temporary_usage.day)
    WHERE day IN (SELECT substr(t.started_utc, 1, 10) FROM agent_tasks t WHERE t.agent_id = OLD.id AND t.started_utc IS NOT NULL);
END;

-- A request to create agents or to change one. AUTOINCREMENT: a number told to a client never comes to mean another request.
CREATE TABLE IF NOT EXISTS agent_requests (
    id             INTEGER PRIMARY KEY AUTOINCREMENT,
    kind           TEXT    NOT NULL CHECK (kind IN ('create', 'update')),
    status         TEXT    NOT NULL CHECK (status IN ('waiting', 'approved', 'denied', 'expired', 'withdrawn', 'outdated')),
    requested_by   TEXT    NOT NULL,
    maker_agent_id INTEGER,
    maker_task_id  INTEGER,
    maker_depth    INTEGER NOT NULL DEFAULT 0,
    request_key    TEXT    NOT NULL,
    outcome        TEXT,
    created_utc    TEXT    NOT NULL,
    decided_utc    TEXT
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_requests_waiting ON agent_requests (id) WHERE status = 'waiting';

-- One agent of a request. agent_id is the agent it made or, for a change, the agent to change.
CREATE TABLE IF NOT EXISTS agent_request_items (
    request_id INTEGER NOT NULL REFERENCES agent_requests (id) ON DELETE CASCADE,
    position   INTEGER NOT NULL,
    plan_json  TEXT    NOT NULL,
    picked     INTEGER NOT NULL DEFAULT 1 CHECK (picked IN (0, 1)),
    agent_id   INTEGER,
    task_id    INTEGER,
    PRIMARY KEY (request_id, position)
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_request_items_agent ON agent_request_items (agent_id) WHERE agent_id IS NOT NULL;

-- The settings an agent had, so that a change can be taken back.
CREATE TABLE IF NOT EXISTS agent_versions (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id      INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    settings_json TEXT    NOT NULL,
    changed_by    TEXT    NOT NULL,
    created_utc   TEXT    NOT NULL
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_versions_agent ON agent_versions (agent_id, id DESC);

-- An agent that goes leaves nothing behind: not in the lists of the agents that could call it, and not in the request that made it.
CREATE TRIGGER IF NOT EXISTS trg_agents_deleted
AFTER DELETE ON agents
BEGIN
    UPDATE agents
    SET delegates_json = (SELECT json_group_array(d.value) FROM json_each(agents.delegates_json) d WHERE d.value <> OLD.id)
    WHERE EXISTS (
        SELECT 1 FROM json_each(CASE WHEN json_valid(agents.delegates_json) THEN agents.delegates_json ELSE '[]' END) d WHERE d.value = OLD.id);
    DELETE FROM agent_requests
    WHERE id IN (SELECT i.request_id FROM agent_request_items i WHERE i.agent_id = OLD.id)
      AND NOT EXISTS (SELECT 1 FROM agent_request_items o WHERE o.request_id = agent_requests.id AND (o.agent_id IS NULL OR o.agent_id <> OLD.id));
    DELETE FROM agent_request_items WHERE agent_id = OLD.id;
END;
