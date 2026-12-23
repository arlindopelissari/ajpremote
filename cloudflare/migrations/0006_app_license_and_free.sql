-- License in the app, Free plan pauses and ads (ADR 0010).

-- Sign-in of the app on one PC. The token is useless without the PC's own key: every request is also signed by it.
CREATE TABLE app_sessions (
  token_hash TEXT PRIMARY KEY,
  customer_id TEXT NOT NULL REFERENCES customers(id),
  device_id TEXT NOT NULL CHECK (length(device_id) = 12 AND device_id NOT GLOB '*[^0-9]*'),
  created_at INTEGER NOT NULL,
  last_seen_at INTEGER NOT NULL,
  expires_at INTEGER NOT NULL
) STRICT;

CREATE INDEX idx_app_sessions_customer ON app_sessions(customer_id);
CREATE INDEX idx_app_sessions_device ON app_sessions(device_id);

-- One row per PC using a seat of the account's license. A PC holds a seat of one account at a time.
CREATE TABLE customer_devices (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  customer_id TEXT NOT NULL REFERENCES customers(id),
  device_id TEXT NOT NULL CHECK (length(device_id) = 12 AND device_id NOT GLOB '*[^0-9]*'),
  bound_at INTEGER NOT NULL,
  last_seen_at INTEGER NOT NULL,
  released_at INTEGER,
  release_reason TEXT CHECK (release_reason IN ('user', 'self', 'other_account', 'device_removed'))
) STRICT;

CREATE UNIQUE INDEX idx_customer_devices_active ON customer_devices(device_id) WHERE released_at IS NULL;
CREATE INDEX idx_customer_devices_customer ON customer_devices(customer_id, released_at);

-- Pauses of the Free plan, per PC, kept here so reopening the app does not restart the sequence.
CREATE TABLE free_usage (
  device_id TEXT PRIMARY KEY CHECK (length(device_id) = 12 AND device_id NOT GLOB '*[^0-9]*'),
  pauses INTEGER NOT NULL CHECK (pauses >= 0),
  last_pause_at INTEGER NOT NULL
) STRICT;

-- Ads shown during the pauses. Text only, drawn by the app; links and images only over https.
CREATE TABLE campaigns (
  id TEXT PRIMARY KEY,
  title TEXT NOT NULL CHECK (length(title) BETWEEN 1 AND 80),
  body TEXT NOT NULL CHECK (length(body) BETWEEN 1 AND 240),
  button_text TEXT CHECK (button_text IS NULL OR length(button_text) BETWEEN 1 AND 30),
  target_url TEXT CHECK (target_url IS NULL OR (target_url LIKE 'https://%' AND length(target_url) <= 300)),
  image_url TEXT CHECK (image_url IS NULL OR (image_url LIKE 'https://%' AND length(image_url) <= 300)),
  starts_at INTEGER NOT NULL,
  ends_at INTEGER,
  priority INTEGER NOT NULL DEFAULT 0,
  active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1))
) STRICT;

INSERT INTO campaigns (id, title, body, button_text, target_url, starts_at, priority) VALUES
  ('desklume-sem-pausas', 'Use o DeskLume sem pausas',
   'Com a licença do DeskLume, suas sessões de suporte não têm interrupções. Assine pelo site em poucos minutos.',
   'Ver planos', 'https://remote.ajptech.com.br/conta', unixepoch(), 0);

-- Values the app reads from the server, changed without a new version of the app.
CREATE TABLE settings (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL,
  updated_at INTEGER NOT NULL
) STRICT;

INSERT INTO settings (key, value, updated_at) VALUES
  ('free_policy', '{"version":1,"intervalSeconds":300,"pauseSeconds":[10,20,30,50,180,360],"resetAfterIdleHours":24}', unixepoch());
