-- The product owner chose access without accounts (ADR 0005). The tables of the login model never held data.
DROP TABLE audit_events;
DROP TABLE sessions;
DROP TABLE devices;
DROP TABLE users;
DROP TABLE tenants;

CREATE TABLE devices (
  id TEXT PRIMARY KEY CHECK (length(id) = 12 AND id NOT GLOB '*[^0-9]*'),
  public_key TEXT NOT NULL UNIQUE,
  fingerprint TEXT NOT NULL CHECK (length(fingerprint) = 64),
  is_temporary INTEGER NOT NULL CHECK (is_temporary IN (0, 1)),
  status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'blocked')),
  created_at INTEGER NOT NULL,
  last_seen_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_devices_last_seen ON devices(is_temporary, last_seen_at);
