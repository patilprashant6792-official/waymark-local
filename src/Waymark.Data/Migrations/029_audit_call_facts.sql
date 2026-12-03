-- What a tool call's result had hidden (count and kinds, never a value), what it read (a file, a terminal, a package) and which command run it
-- started, kept on the call's own row: the Home line and Stats read them without a join. The separate exposure-ledger rows written before stay
-- readable until they age out of the audit period.
ALTER TABLE audit_entries ADD COLUMN redacted_count INTEGER;
ALTER TABLE audit_entries ADD COLUMN redacted_kinds TEXT;
ALTER TABLE audit_entries ADD COLUMN source TEXT;
ALTER TABLE audit_entries ADD COLUMN run_id INTEGER;

CREATE INDEX ix_audit_category_ts ON audit_entries (category, ts_utc);
CREATE INDEX ix_audit_redacted ON audit_entries (ts_utc) WHERE redacted_count > 0;
CREATE INDEX ix_audit_run ON audit_entries (run_id) WHERE run_id IS NOT NULL;

-- The dashboard's card grid is gone, and with it the saved arrangement. Tool inputs and outputs are now always kept for 10 days, so the owner's
-- switch and period are gone too.
DELETE FROM settings WHERE scope_kind = 'global' AND key IN ('ui.dashboard_layout', 'audit.payloads_enabled', 'audit.payload_days');
