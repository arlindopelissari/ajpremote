-- Customer accounts for the paid plans (ADR 0008). The Free plan stays without an account (ADR 0005).
-- Only hashes of passwords, session cookies and e-mailed codes are stored; never the values themselves.

CREATE TABLE customers (
  id TEXT PRIMARY KEY,
  email TEXT NOT NULL UNIQUE COLLATE NOCASE CHECK (length(email) BETWEEN 3 AND 254),
  name TEXT NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
  password_hash TEXT NOT NULL,
  email_verified_at INTEGER,
  status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'disabled')),
  created_at INTEGER NOT NULL,
  password_changed_at INTEGER NOT NULL
) STRICT;

-- A browser session: the cookie holds a random value, the table only its SHA-256.
CREATE TABLE customer_sessions (
  token_hash TEXT PRIMARY KEY CHECK (length(token_hash) = 64),
  customer_id TEXT NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
  created_at INTEGER NOT NULL,
  last_seen_at INTEGER NOT NULL,
  expires_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_customer_sessions_customer ON customer_sessions(customer_id);
CREATE INDEX idx_customer_sessions_expiry ON customer_sessions(expires_at);

-- One-time codes sent by e-mail: confirm the address or choose a new password.
CREATE TABLE customer_tokens (
  token_hash TEXT PRIMARY KEY CHECK (length(token_hash) = 64),
  customer_id TEXT NOT NULL REFERENCES customers(id) ON DELETE CASCADE,
  purpose TEXT NOT NULL CHECK (purpose IN ('verify_email', 'reset_password')),
  created_at INTEGER NOT NULL,
  expires_at INTEGER NOT NULL,
  used_at INTEGER
) STRICT;

CREATE INDEX idx_customer_tokens_customer ON customer_tokens(customer_id, purpose);
CREATE INDEX idx_customer_tokens_expiry ON customer_tokens(expires_at);

-- Filled by the payment flow (Mercado Pago, next step). The portal only reads it.
CREATE TABLE subscriptions (
  id TEXT PRIMARY KEY,
  customer_id TEXT NOT NULL REFERENCES customers(id),
  plan TEXT NOT NULL CHECK (plan IN ('monthly', 'annual')),
  devices INTEGER NOT NULL CHECK (devices >= 1),
  status TEXT NOT NULL CHECK (status IN ('active', 'past_due', 'canceled', 'expired')),
  current_period_end INTEGER NOT NULL,
  provider TEXT NOT NULL CHECK (provider IN ('mercadopago')),
  provider_reference TEXT,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_subscriptions_customer ON subscriptions(customer_id, status);

-- Append-only record of account events. The address is cut to its network (IPv4 /24, IPv6 /48).
CREATE TABLE customer_audit (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  customer_id TEXT,
  action TEXT NOT NULL,
  result TEXT NOT NULL,
  network TEXT,
  occurred_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_customer_audit_customer ON customer_audit(customer_id, occurred_at);

CREATE TRIGGER customer_audit_append_only_update BEFORE UPDATE ON customer_audit
BEGIN
  SELECT RAISE(ABORT, 'customer_audit is append-only');
END;

CREATE TRIGGER customer_audit_append_only_delete BEFORE DELETE ON customer_audit
BEGIN
  SELECT RAISE(ABORT, 'customer_audit is append-only');
END;
