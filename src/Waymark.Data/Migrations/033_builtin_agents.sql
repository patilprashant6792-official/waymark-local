-- Built-in agents: agents Waymark ships and maintains, described by manifests inside the program. builtin_id is the manifest's id (also the
-- agent's name), builtin_version the manifest version last applied, builtin_retired marks one Waymark no longer ships (switched off, kept for
-- its history). A job that comes from a manifest is marked builtin: the owner may switch it on or off but not change or delete it.
-- The added columns cannot be added twice (ALTER TABLE ADD COLUMN), as for every earlier migration that adds one.
ALTER TABLE agents ADD COLUMN builtin_id TEXT;
ALTER TABLE agents ADD COLUMN builtin_version INTEGER;
ALTER TABLE agents ADD COLUMN builtin_retired INTEGER NOT NULL DEFAULT 0 CHECK (builtin_retired IN (0, 1));

CREATE UNIQUE INDEX IF NOT EXISTS ux_agents_builtin ON agents (builtin_id) WHERE builtin_id IS NOT NULL;

ALTER TABLE agent_jobs ADD COLUMN builtin INTEGER NOT NULL DEFAULT 0 CHECK (builtin IN (0, 1));
