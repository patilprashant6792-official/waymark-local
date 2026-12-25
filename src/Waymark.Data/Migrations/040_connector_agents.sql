-- Several agents for one connected app. The sign-in and the app's tool list stay shared; how far an agent may go and its choice for each tool become
-- its own. The agent an app was connected with is its main one: there is exactly one, and it goes only with the connector.
ALTER TABLE agents ADD COLUMN connector_access TEXT CHECK (connector_access IN ('look', 'change'));

ALTER TABLE agents ADD COLUMN connector_main INTEGER NOT NULL DEFAULT 0;

UPDATE agents
SET connector_main = 1,
    connector_access = COALESCE((SELECT c.access FROM connectors c WHERE c.id = agents.connector_id), 'look')
WHERE connector_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS connector_agent_tools (
    agent_id INTEGER NOT NULL REFERENCES agents (id) ON DELETE CASCADE,
    remote_name TEXT NOT NULL,
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    asks_first INTEGER NOT NULL CHECK (asks_first IN (0, 1)),
    review TEXT NOT NULL CHECK (review IN ('none', 'new', 'changed')),
    PRIMARY KEY (agent_id, remote_name)
);

INSERT INTO connector_agent_tools (agent_id, remote_name, enabled, asks_first, review)
SELECT a.id, t.remote_name, t.enabled, t.asks_first, t.review
FROM connector_tools t
JOIN agents a ON a.connector_id = t.connector_id;

DROP INDEX IF EXISTS ux_agents_connector;

CREATE INDEX IF NOT EXISTS ix_agents_connector ON agents (connector_id) WHERE connector_id IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_agents_connector_main ON agents (connector_id) WHERE connector_main = 1;

ALTER TABLE connector_tools DROP COLUMN enabled;

ALTER TABLE connector_tools DROP COLUMN asks_first;

ALTER TABLE connector_tools DROP COLUMN review;

ALTER TABLE connectors DROP COLUMN access;
