-- Administrative panel (ADR 0011). An administrator is a customer account listed here, and always uses a second step
-- (TOTP). The TOTP secret is stored encrypted with a key derived from the PASSWORD_PEPPER secret, never in clear.
-- Administrators are added only by a command run by the company (wrangler d1 execute), never from the panel.

CREATE TABLE admins (
  customer_id TEXT PRIMARY KEY REFERENCES customers(id),
  role TEXT NOT NULL DEFAULT 'owner' CHECK (role IN ('owner')),
  totp_secret TEXT,
  -- Last 30-second step accepted: the same code is never accepted twice.
  totp_last_step INTEGER NOT NULL DEFAULT 0,
  -- Setting up the second step: a one-time link sent by e-mail, and the secret being confirmed.
  setup_token_hash TEXT CHECK (setup_token_hash IS NULL OR length(setup_token_hash) = 64),
  setup_expires_at INTEGER,
  setup_sent_at INTEGER,
  pending_secret TEXT,
  failed_codes INTEGER NOT NULL DEFAULT 0,
  -- How many times the account was locked for wrong codes in a row: each lock lasts twice as long, up to one day.
  code_locks INTEGER NOT NULL DEFAULT 0,
  locked_until INTEGER,
  created_at INTEGER NOT NULL
) STRICT;

CREATE TABLE admin_sessions (
  token_hash TEXT PRIMARY KEY CHECK (length(token_hash) = 64),
  customer_id TEXT NOT NULL REFERENCES admins(customer_id) ON DELETE CASCADE,
  created_at INTEGER NOT NULL,
  last_seen_at INTEGER NOT NULL,
  expires_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_admin_sessions_expiry ON admin_sessions(expires_at);

-- Everything done in the panel, with the values before and after. Append-only: nothing may change or remove it.
CREATE TABLE admin_audit (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  admin_id TEXT,
  action TEXT NOT NULL,
  target TEXT,
  before_value TEXT,
  after_value TEXT,
  network TEXT,
  occurred_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_admin_audit_time ON admin_audit(occurred_at);

CREATE TRIGGER admin_audit_append_only_update BEFORE UPDATE ON admin_audit
BEGIN
  SELECT RAISE(ABORT, 'admin_audit is append-only');
END;

CREATE TRIGGER admin_audit_append_only_delete BEFORE DELETE ON admin_audit
BEGIN
  SELECT RAISE(ABORT, 'admin_audit is append-only');
END;
