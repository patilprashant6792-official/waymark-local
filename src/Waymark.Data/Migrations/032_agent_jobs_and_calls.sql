-- Agents working together: each agent's jobs (scheduled work, on a cron expression or every few minutes), which agents an agent may give work
-- to, and who asked for each task (the task above it, the client, how deep in a chain, the job). The single schedule an agent could have before
-- becomes its first job. Parent and job ids are plain numbers, not foreign keys: a pruned parent or a deleted job leaves the number behind, and
-- the page says it is gone.
-- The tables and the copy are safe to run again; the added columns are not (ALTER TABLE ADD COLUMN), as for every earlier migration that adds one.
CREATE TABLE IF NOT EXISTS agent_jobs (
    id             INTEGER PRIMARY KEY,
    agent_id       INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    name           TEXT    NOT NULL CHECK (length(name) BETWEEN 1 AND 60),
    cron           TEXT,
    every_minutes  INTEGER CHECK (every_minutes IS NULL OR every_minutes BETWEEN 5 AND 10080),
    time_zone      TEXT    NOT NULL,
    prompt         TEXT    NOT NULL,
    workspace      TEXT,
    enabled        INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1)),
    last_run_utc   TEXT,
    next_run_utc   TEXT,
    created_utc    TEXT    NOT NULL,
    updated_utc    TEXT    NOT NULL,
    changed_by     TEXT    NOT NULL,
    CHECK ((cron IS NULL) <> (every_minutes IS NULL))
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_jobs_agent ON agent_jobs (agent_id);
CREATE INDEX IF NOT EXISTS ix_agent_jobs_due ON agent_jobs (next_run_utc) WHERE enabled = 1 AND next_run_utc IS NOT NULL;

-- The old schedule: every N minutes, next due N minutes after its last run, or now when it never ran.
INSERT INTO agent_jobs (agent_id, name, every_minutes, time_zone, prompt, workspace, enabled, last_run_utc, next_run_utc, created_utc, updated_utc, changed_by)
SELECT id, 'schedule', schedule_minutes, 'UTC', schedule_prompt, schedule_workspace, 1, last_scheduled_utc,
       CASE WHEN last_scheduled_utc IS NULL THEN strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
            ELSE strftime('%Y-%m-%dT%H:%M:%fZ', last_scheduled_utc, '+' || schedule_minutes || ' minutes') END,
       updated_utc, updated_utc, changed_by
FROM agents
WHERE schedule_minutes BETWEEN 5 AND 10080 AND schedule_prompt IS NOT NULL;

UPDATE agents SET schedule_minutes = NULL, schedule_prompt = NULL, schedule_workspace = NULL, last_scheduled_utc = NULL
WHERE schedule_minutes IS NOT NULL OR schedule_prompt IS NOT NULL;

-- The agents an agent may give work to with the agents tool, by id.
ALTER TABLE agents ADD COLUMN delegates_json TEXT NOT NULL DEFAULT '[]';

ALTER TABLE agent_tasks ADD COLUMN parent_task_id INTEGER;
ALTER TABLE agent_tasks ADD COLUMN requested_by TEXT;
ALTER TABLE agent_tasks ADD COLUMN depth INTEGER NOT NULL DEFAULT 0 CHECK (depth BETWEEN 0 AND 8);
ALTER TABLE agent_tasks ADD COLUMN job_id INTEGER;

CREATE INDEX IF NOT EXISTS ix_agent_tasks_parent ON agent_tasks (parent_task_id) WHERE parent_task_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_agent_tasks_requested ON agent_tasks (requested_by, status) WHERE requested_by IS NOT NULL;
