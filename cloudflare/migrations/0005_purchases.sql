-- Purchase of a subscription period on the account page (ADR 0009): Checkout Pro through the Orders API.

-- Prices live here, in cents, so the page and the app never decide them (plan, rule 1).
CREATE TABLE plans (
  id TEXT PRIMARY KEY CHECK (id IN ('monthly', 'annual')),
  months INTEGER NOT NULL CHECK (months IN (1, 12)),
  price_cents INTEGER NOT NULL CHECK (price_cents > 0),
  updated_at INTEGER NOT NULL
) STRICT;

INSERT INTO plans (id, months, price_cents, updated_at) VALUES
  ('monthly', 1, 6900, unixepoch()),
  ('annual', 12, 59900, unixepoch());

-- One row per checkout started. Our id is the order's external_reference; the period is granted once, when the
-- order is confirmed with Mercado Pago as paid.
CREATE TABLE purchases (
  id TEXT PRIMARY KEY,
  customer_id TEXT NOT NULL REFERENCES customers(id),
  plan TEXT NOT NULL REFERENCES plans(id),
  devices INTEGER NOT NULL CHECK (devices BETWEEN 1 AND 50),
  amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
  provider_order_id TEXT UNIQUE,
  status TEXT NOT NULL CHECK (status IN ('created', 'paid', 'canceled', 'expired', 'refunded')),
  live_mode INTEGER NOT NULL CHECK (live_mode IN (0, 1)),
  created_at INTEGER NOT NULL,
  paid_at INTEGER,
  checked_at INTEGER,
  -- 'period' buys a new or next period; 'upgrade' pays the difference to a larger plan of the running subscription.
  kind TEXT NOT NULL DEFAULT 'period' CHECK (kind IN ('period', 'upgrade')),
  -- For an upgrade: the subscription it was priced against, so it only applies if that has not changed.
  from_plan TEXT,
  from_devices INTEGER,
  base_end INTEGER,
  -- Marks which confirmation granted the purchase, so two confirmations at once grant it only once.
  grant_nonce TEXT
) STRICT;

CREATE INDEX idx_purchases_customer ON purchases(customer_id, created_at);
CREATE INDEX idx_purchases_pending ON purchases(status, created_at);

-- At most one active subscription per customer, so a renewal never extends two rows.
CREATE UNIQUE INDEX idx_subscriptions_one_active ON subscriptions(customer_id) WHERE status = 'active';
