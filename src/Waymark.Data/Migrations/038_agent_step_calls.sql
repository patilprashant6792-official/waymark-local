-- An agent's transcript is short: arguments and results are cut. call_id is the audit row of a call, where its whole input and output are kept for a
-- while (a plain number: the audit is pruned on its own). intent says in a few words what the call asked for, so a line reads before it is opened.
ALTER TABLE agent_task_steps ADD COLUMN call_id INTEGER;
ALTER TABLE agent_task_steps ADD COLUMN intent TEXT;
