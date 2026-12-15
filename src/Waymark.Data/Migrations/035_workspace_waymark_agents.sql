-- Whether Waymark's built-in agents (the cartographer, the memory steward) may work in a workspace. Opt-in: 0 for every workspace, the ones that
-- exist now included, so no tokens are spent on a folder the owner has not chosen; the owner switches it on on the workspace's page. The owner's
-- own agents are not affected: they keep their own workspace lists.
ALTER TABLE workspaces ADD COLUMN waymark_agents INTEGER NOT NULL DEFAULT 0 CHECK (waymark_agents IN (0, 1));
