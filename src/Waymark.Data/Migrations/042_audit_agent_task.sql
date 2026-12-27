-- The agent's task a call of the agents tool was about (the first, when it named several), so Home can show one line for a piece of work instead
-- of one for every run, ask and status. Calls whose answer is still kept learn it from its first words: "Task #442 for reviewer: ...".
ALTER TABLE audit_entries ADD COLUMN agent_task_id INTEGER;

UPDATE audit_entries SET agent_task_id = (
    SELECT CAST(substr(p.output_text, 7, 18) AS INTEGER) FROM audit_payloads p WHERE p.audit_id = audit_entries.id AND p.output_text GLOB 'Task #[0-9]*')
WHERE category = 'tool' AND action = 'agents' AND outcome = 'ok';
