-- Agents: background workers the owner configures (a model, instructions, the tools and workspaces they may use) and the queue of tasks they
-- run. Every task runs as its own MCP client of this Waymark, so its tool calls are audited like any other; these tables keep only the agent
-- settings, the queue, the totals of each run and a short transcript. Workspaces are kept by name, as the owner sees them.
-- Only new objects, each IF NOT EXISTS, so running it again (a test that takes the schema back to an older version) changes nothing.
CREATE TABLE IF NOT EXISTS agents (
    id                    INTEGER PRIMARY KEY,
    name                  TEXT    NOT NULL COLLATE NOCASE UNIQUE,
    description           TEXT    NOT NULL DEFAULT '',
    provider              TEXT    NOT NULL,
    model                 TEXT    NOT NULL,
    instructions          TEXT    NOT NULL,
    tools_json            TEXT    NOT NULL,
    workspaces_json       TEXT    NOT NULL DEFAULT '[]',
    approval_mode         TEXT    NOT NULL CHECK (approval_mode IN ('auto', 'ask')),
    max_turns             INTEGER NOT NULL,
    max_output_tokens     INTEGER NOT NULL,
    task_timeout_seconds  INTEGER NOT NULL,
    daily_token_budget    INTEGER NOT NULL DEFAULT 0,
    schedule_minutes      INTEGER,
    schedule_prompt       TEXT,
    schedule_workspace    TEXT,
    enabled               INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1)),
    last_scheduled_utc    TEXT,
    created_utc           TEXT    NOT NULL,
    updated_utc           TEXT    NOT NULL,
    changed_by            TEXT    NOT NULL
) STRICT;

-- The queue and the history in one table: a task is queued, then running, then ends. dedupe_key keeps a schedule from piling up runs.
CREATE TABLE IF NOT EXISTS agent_tasks (
    id                  INTEGER PRIMARY KEY,
    agent_id            INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    prompt              TEXT    NOT NULL,
    workspace           TEXT,
    source              TEXT    NOT NULL,
    dedupe_key          TEXT,
    priority            INTEGER NOT NULL DEFAULT 0,
    status              TEXT    NOT NULL CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'cancelled')),
    attempts            INTEGER NOT NULL DEFAULT 0,
    created_utc         TEXT    NOT NULL,
    started_utc         TEXT,
    finished_utc        TEXT,
    summary             TEXT,
    error               TEXT,
    input_tokens        INTEGER NOT NULL DEFAULT 0,
    output_tokens       INTEGER NOT NULL DEFAULT 0,
    cache_read_tokens   INTEGER NOT NULL DEFAULT 0,
    cache_write_tokens  INTEGER NOT NULL DEFAULT 0,
    turns               INTEGER NOT NULL DEFAULT 0,
    tool_calls          INTEGER NOT NULL DEFAULT 0,
    model               TEXT
) STRICT;

CREATE INDEX IF NOT EXISTS ix_agent_tasks_queue ON agent_tasks (status, priority DESC, id);
CREATE INDEX IF NOT EXISTS ix_agent_tasks_agent ON agent_tasks (agent_id, id DESC);
CREATE INDEX IF NOT EXISTS ix_agent_tasks_dedupe ON agent_tasks (agent_id, dedupe_key) WHERE dedupe_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_agent_tasks_finished ON agent_tasks (finished_utc) WHERE finished_utc IS NOT NULL;

-- A short transcript of each run (text cut on the way in); the full tool inputs and outputs are in the audit trail.
CREATE TABLE IF NOT EXISTS agent_task_steps (
    id           INTEGER PRIMARY KEY,
    task_id      INTEGER NOT NULL REFERENCES agent_tasks (id) ON DELETE CASCADE,
    seq          INTEGER NOT NULL,
    kind         TEXT    NOT NULL CHECK (kind IN ('text', 'toolcall', 'toolresult', 'note', 'error')),
    tool         TEXT,
    text         TEXT    NOT NULL,
    is_error     INTEGER NOT NULL DEFAULT 0 CHECK (is_error IN (0, 1)),
    created_utc  TEXT    NOT NULL
) STRICT;

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_task_steps_seq ON agent_task_steps (task_id, seq);
