-- Connectors: outside apps, each with one agent of its own. A connector's on-off switch is its agent's enabled column. Sign-ins are kept apart and
-- encrypted, so no list of connectors can carry one. agents.connector_id is a plain number (like parent_task_id): a column with a foreign key
-- could not be dropped again. ConnectorStore deletes a connector's agent itself.
CREATE TABLE IF NOT EXISTS connectors (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    slug TEXT NOT NULL COLLATE NOCASE UNIQUE,
    source TEXT NOT NULL CHECK (source IN ('shipped', 'address')),
    name TEXT NOT NULL,
    does TEXT NOT NULL,
    changes TEXT NOT NULL DEFAULT '',
    address TEXT NOT NULL,
    sign_in TEXT NOT NULL CHECK (sign_in IN ('browser', 'none', 'token', 'ownapp')),
    access TEXT NOT NULL CHECK (access IN ('look', 'change')),
    state TEXT NOT NULL CHECK (state IN ('connected', 'signedout', 'disconnected')),
    state_detail TEXT,
    tools_read_utc TEXT,
    created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS connector_secrets (
    connector_id INTEGER NOT NULL REFERENCES connectors (id) ON DELETE CASCADE,
    kind TEXT NOT NULL,
    value TEXT NOT NULL,
    updated_utc TEXT NOT NULL,
    PRIMARY KEY (connector_id, kind)
);

CREATE TABLE IF NOT EXISTS connector_tools (
    connector_id INTEGER NOT NULL REFERENCES connectors (id) ON DELETE CASCADE,
    remote_name TEXT NOT NULL,
    name TEXT NOT NULL,
    label TEXT NOT NULL,
    description TEXT NOT NULL,
    schema_json TEXT NOT NULL,
    fingerprint TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('look', 'change')),
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    asks_first INTEGER NOT NULL CHECK (asks_first IN (0, 1)),
    review TEXT NOT NULL CHECK (review IN ('none', 'new', 'changed')),
    PRIMARY KEY (connector_id, remote_name)
);

-- Per connector, not global: "shop" with x_y and "shop-x" with y make the same name, and a call is always looked up in the caller's own connector.
CREATE UNIQUE INDEX IF NOT EXISTS ux_connector_tools_name ON connector_tools (connector_id, name);

ALTER TABLE agents ADD COLUMN connector_id INTEGER;

CREATE UNIQUE INDEX IF NOT EXISTS ux_agents_connector ON agents (connector_id) WHERE connector_id IS NOT NULL;
