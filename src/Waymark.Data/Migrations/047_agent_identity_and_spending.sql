-- Whose work it is goes by the agent's number: a name can change, and after a deletion another agent can have it. And what a run spent stays on
-- record when it starts again, or when its agent is deleted.

ALTER TABLE agent_tasks ADD COLUMN requested_by_agent_id INTEGER;
ALTER TABLE agent_threads ADD COLUMN opened_by_agent_id INTEGER;

-- Work from before: the agent of the task that handed it on; when that task is gone, the agent of that name if it already existed then.
UPDATE agent_tasks
SET requested_by_agent_id = COALESCE(
    (SELECT p.agent_id FROM agent_tasks p WHERE p.id = agent_tasks.parent_task_id),
    (SELECT a.id FROM agents a WHERE 'agent:' || a.name = agent_tasks.requested_by AND a.created_utc <= agent_tasks.created_utc))
WHERE source = 'agent';

UPDATE agent_threads
SET opened_by_agent_id = COALESCE(
    (SELECT t.requested_by_agent_id FROM agent_tasks t WHERE t.thread_id = agent_threads.id AND t.thread_turn = 1),
    (SELECT a.id FROM agents a WHERE 'agent:' || a.name = agent_threads.opened_by AND a.created_utc <= agent_threads.created_utc))
WHERE opened_by LIKE 'agent:%';

-- What a task spent in runs that were interrupted: Waymark stopped, and the task started again from the beginning. The task's own row counts its
-- current run only.
CREATE TABLE IF NOT EXISTS agent_task_attempts (
    task_id            INTEGER NOT NULL REFERENCES agent_tasks (id) ON DELETE CASCADE,
    started_utc        TEXT    NOT NULL,
    input_tokens       INTEGER NOT NULL,
    output_tokens      INTEGER NOT NULL,
    cache_read_tokens  INTEGER NOT NULL,
    cache_write_tokens INTEGER NOT NULL,
    PRIMARY KEY (task_id, started_utc)
) STRICT;

-- Every run with what it counts against a daily budget. Cache reads cost about a tenth and would swamp the figure.
CREATE VIEW IF NOT EXISTS agent_spending AS
SELECT t.agent_id, t.started_utc, t.input_tokens + t.output_tokens + t.cache_write_tokens AS tokens
FROM agent_tasks t WHERE t.started_utc IS NOT NULL
UNION ALL
SELECT t.agent_id, x.started_utc, x.input_tokens + x.output_tokens + x.cache_write_tokens
FROM agent_task_attempts x JOIN agent_tasks t ON t.id = x.task_id;

-- Deleted agents that were there to stay count in the day's total too, but not in the budget temporary agents share.
ALTER TABLE agent_temporary_usage ADD COLUMN other_tokens INTEGER NOT NULL DEFAULT 0;

DROP TRIGGER IF EXISTS trg_agents_temporary_usage;

CREATE TRIGGER trg_agents_temporary_usage
BEFORE DELETE ON agents
BEGIN
    INSERT OR IGNORE INTO agent_temporary_usage (day, tokens)
    SELECT DISTINCT substr(s.started_utc, 1, 10), 0 FROM agent_spending s WHERE s.agent_id = OLD.id;
    UPDATE agent_temporary_usage
    SET tokens = tokens + CASE WHEN OLD.idle_minutes IS NULL THEN 0 ELSE
            (SELECT COALESCE(SUM(s.tokens), 0) FROM agent_spending s WHERE s.agent_id = OLD.id AND substr(s.started_utc, 1, 10) = agent_temporary_usage.day) END,
        other_tokens = other_tokens + CASE WHEN OLD.idle_minutes IS NOT NULL THEN 0 ELSE
            (SELECT COALESCE(SUM(s.tokens), 0) FROM agent_spending s WHERE s.agent_id = OLD.id AND substr(s.started_utc, 1, 10) = agent_temporary_usage.day) END
    WHERE day IN (SELECT substr(s.started_utc, 1, 10) FROM agent_spending s WHERE s.agent_id = OLD.id);
END;
