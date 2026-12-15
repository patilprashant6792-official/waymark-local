-- Why each agent task ended (done, turn limit, time limit, no key, cancelled with the task that handed it on...), so the task page offers the fix
-- that matches instead of reading the message. Stored as the lower-case name of AgentEndReason; null while a task is open and for tasks that
-- ended before this column existed. No CHECK: a reason a newer Waymark adds must still read back (as unknown) after a downgrade.
-- The added column cannot be added twice (ALTER TABLE ADD COLUMN), as for every earlier migration that adds one.
ALTER TABLE agent_tasks ADD COLUMN end_reason TEXT;
