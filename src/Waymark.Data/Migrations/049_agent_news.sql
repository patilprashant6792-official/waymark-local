-- What of an agent's work its owner wants to hear about, in their own words. Empty: the general rule every agent has.
ALTER TABLE agents ADD COLUMN news TEXT NOT NULL DEFAULT '';

-- What an agent calls its own update. Null: Waymark took it from the agent's answer, or it is from before this was asked.
ALTER TABLE wall_posts ADD COLUMN label TEXT CHECK (label IS NULL OR label IN ('news', 'routine'));
