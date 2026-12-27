-- Home asks for each piece of an agent's work whether a client's call was about it, so a call is found by the task it names.
CREATE INDEX ix_audit_agent_task ON audit_entries (agent_task_id) WHERE agent_task_id IS NOT NULL;
