-- What every run of an agent cost, by model. It outlives the run and its agent, so it refers to neither: a month's total does not shrink when old runs
-- are removed. Costs are in billionths of a US dollar. Only new objects, so nothing that was there changes.

CREATE TABLE IF NOT EXISTS agent_costs (
    task_id            INTEGER NOT NULL,
    started_utc        TEXT    NOT NULL,
    model              TEXT    NOT NULL,
    state              TEXT    NOT NULL CHECK (state IN ('live', 'estimate', 'none')),
    provider           TEXT    NOT NULL,
    agent_id           INTEGER NOT NULL,
    agent_name         TEXT    NOT NULL,
    result             TEXT    NOT NULL DEFAULT 'open' CHECK (result IN ('open', 'useful', 'quiet', 'failed')),
    requests           INTEGER NOT NULL DEFAULT 0,
    input_tokens       INTEGER NOT NULL DEFAULT 0,
    output_tokens      INTEGER NOT NULL DEFAULT 0,
    cache_read_tokens  INTEGER NOT NULL DEFAULT 0,
    cache_write_tokens INTEGER NOT NULL DEFAULT 0,
    input_cost         INTEGER NOT NULL DEFAULT 0,
    output_cost        INTEGER NOT NULL DEFAULT 0,
    cache_read_cost    INTEGER NOT NULL DEFAULT 0,
    cache_write_cost   INTEGER NOT NULL DEFAULT 0,
    updated_utc        TEXT    NOT NULL,
    PRIMARY KEY (task_id, started_utc, model, state)
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_costs_started ON agent_costs (started_utc);
CREATE INDEX IF NOT EXISTS ix_agent_costs_agent ON agent_costs (agent_id, started_utc);
CREATE INDEX IF NOT EXISTS ix_agent_costs_unpriced ON agent_costs (provider, model) WHERE state = 'none';

-- The runs there are already: their tokens are known, their price is not. Waymark prices them as soon as it has read the prices, and calls it an estimate.
INSERT OR IGNORE INTO agent_costs (
    task_id, started_utc, model, state, provider, agent_id, agent_name, result, requests, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, updated_utc)
SELECT
    s.task_id, s.started_utc, COALESCE(t.model, a.model), 'none', a.provider, a.id, a.name,
    CASE
        WHEN t.status = 'succeeded' THEN CASE WHEN COALESCE(r.quiet, 0) = 1 THEN 'quiet' ELSE 'useful' END
        WHEN t.status IN ('failed', 'cancelled') THEN 'failed'
        ELSE 'open'
    END,
    s.requests, s.input_tokens, s.output_tokens, s.cache_read_tokens, s.cache_write_tokens, s.started_utc
FROM (
    SELECT id AS task_id, COALESCE(started_utc, created_utc) AS started_utc, turns AS requests, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens FROM agent_tasks
    UNION ALL
    SELECT task_id, started_utc, 0, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens FROM agent_task_attempts
) s
JOIN agent_tasks t ON t.id = s.task_id
JOIN agents a ON a.id = t.agent_id
LEFT JOIN agent_trail r ON r.task_id = t.id
WHERE s.input_tokens + s.output_tokens + s.cache_read_tokens + s.cache_write_tokens > 0;

-- Every way a task can end passes here. Whether it was quiet is written a moment later in the same write (agent_trail).
CREATE TRIGGER IF NOT EXISTS trg_agent_tasks_costs_ended
AFTER UPDATE OF status ON agent_tasks
WHEN NEW.status IN ('succeeded', 'failed', 'cancelled') AND OLD.status IN ('queued', 'running')
BEGIN
    UPDATE agent_costs SET result = CASE WHEN NEW.status = 'succeeded' THEN 'useful' ELSE 'failed' END WHERE task_id = NEW.id;
END;

CREATE TRIGGER IF NOT EXISTS trg_agent_trail_costs_quiet
AFTER UPDATE OF quiet ON agent_trail
WHEN NEW.quiet = 1 AND OLD.quiet = 0
BEGIN
    UPDATE agent_costs SET result = 'quiet' WHERE task_id = NEW.task_id AND result = 'useful';
END;

-- Work that goes away while it runs, because its agent was deleted, never ends.
CREATE TRIGGER IF NOT EXISTS trg_agent_tasks_costs_gone
BEFORE DELETE ON agent_tasks
WHEN OLD.status IN ('queued', 'running')
BEGIN
    UPDATE agent_costs SET result = 'failed' WHERE task_id = OLD.id AND result = 'open';
END;
