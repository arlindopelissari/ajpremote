-- Fixes from the security review of ADR 0008.

-- Wrong passwords per account: after 5, sign-in waits, doubling up to one day. Reset by a correct sign-in or a new password.
ALTER TABLE customers ADD COLUMN failed_logins INTEGER NOT NULL DEFAULT 0;
ALTER TABLE customers ADD COLUMN locked_until INTEGER;
-- Last "you already have an account" notice: at most one per 10 minutes per address.
ALTER TABLE customers ADD COLUMN last_notice_at INTEGER;

-- The account log is kept for one year (LGPD: retention stated in ADR 0008). Before that, nothing may remove it.
DROP TRIGGER customer_audit_append_only_delete;
CREATE TRIGGER customer_audit_append_only_delete BEFORE DELETE ON customer_audit
WHEN old.occurred_at > unixepoch() - 31536000
BEGIN
  SELECT RAISE(ABORT, 'customer_audit is append-only for one year');
END;
