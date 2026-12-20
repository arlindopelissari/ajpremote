PRAGMA foreign_keys = ON;

CREATE TABLE tenants (
  id TEXT PRIMARY KEY,
  display_name TEXT NOT NULL,
  status TEXT NOT NULL CHECK (status IN ('active', 'disabled')),
  created_at INTEGER NOT NULL
) STRICT;

CREATE TABLE users (
  tenant_id TEXT NOT NULL REFERENCES tenants(id),
  oidc_subject TEXT NOT NULL,
  roles_json TEXT NOT NULL CHECK (json_valid(roles_json)),
  status TEXT NOT NULL CHECK (status IN ('active', 'disabled')),
  created_at INTEGER NOT NULL,
  PRIMARY KEY (tenant_id, oidc_subject)
) STRICT;

CREATE TABLE devices (
  id TEXT PRIMARY KEY CHECK (length(id) = 12 AND id NOT GLOB '*[^0-9]*'),
  tenant_id TEXT NOT NULL REFERENCES tenants(id),
  identity_subject TEXT NOT NULL,
  public_key TEXT NOT NULL,
  status TEXT NOT NULL CHECK (status IN ('active', 'revoked')),
  created_at INTEGER NOT NULL,
  revoked_at INTEGER,
  UNIQUE (tenant_id, identity_subject),
  FOREIGN KEY (tenant_id, identity_subject) REFERENCES users(tenant_id, oidc_subject)
) STRICT;

CREATE TABLE sessions (
  id TEXT PRIMARY KEY,
  tenant_id TEXT NOT NULL REFERENCES tenants(id),
  device_id TEXT NOT NULL REFERENCES devices(id),
  operator_subject TEXT NOT NULL,
  state TEXT NOT NULL CHECK (state IN ('Requested', 'Accepted', 'Negotiating', 'Connected', 'Ended', 'Rejected', 'Expired')),
  can_view INTEGER NOT NULL CHECK (can_view IN (0, 1)),
  can_control INTEGER NOT NULL CHECK (can_control IN (0, 1)),
  created_at INTEGER NOT NULL,
  expires_at INTEGER NOT NULL,
  ended_at INTEGER,
  FOREIGN KEY (tenant_id, operator_subject) REFERENCES users(tenant_id, oidc_subject),
  CHECK (expires_at > created_at)
) STRICT;

CREATE TABLE audit_events (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  tenant_id TEXT NOT NULL REFERENCES tenants(id),
  actor_subject TEXT NOT NULL,
  action TEXT NOT NULL,
  result TEXT NOT NULL,
  correlation_id TEXT NOT NULL,
  occurred_at INTEGER NOT NULL,
  metadata_json TEXT CHECK (metadata_json IS NULL OR json_valid(metadata_json))
) STRICT;

CREATE INDEX idx_devices_tenant_id ON devices(tenant_id, id);
CREATE INDEX idx_sessions_tenant_device ON sessions(tenant_id, device_id);
CREATE INDEX idx_sessions_tenant_operator ON sessions(tenant_id, operator_subject);
CREATE INDEX idx_audit_tenant_time ON audit_events(tenant_id, occurred_at);
