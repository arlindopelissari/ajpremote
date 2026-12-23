import { currentCustomer, readBody, recordAudit } from "./accounts";
import type { Env } from "./env";
import { HttpError, json } from "./http";

/**
 * Buying a subscription period on the account page (ADR 0009), with Mercado Pago Checkout Pro through the Orders
 * API. The server sets the price, creates the order and is the only one that decides a purchase was paid: it asks
 * Mercado Pago for the order itself and never trusts what comes back in the return address.
 */
const DEFAULT_API_BASE = "https://api.mercadopago.com";
const MAXIMUM_DEVICES = 50;
const DISCOUNT_PERCENT = 3;
const DISCOUNT_FROM_DEVICES = 2;
const OPEN_CHECKOUTS_PER_HOUR = 5;
const RECHECK_SECONDS = 30;
/** A purchase still without an order this long after it started lost its order call and is closed. */
const ORDER_CALL_GRACE_SECONDS = 300;
/** Closed without Mercado Pago's word only after this long; before that only Mercado Pago's own status closes it. */
const GIVE_UP_SECONDS = 30 * 24 * 3600;
const PROVIDER_TIMEOUT_MS = 10_000;
const PLAN_NAMES: Record<string, string> = { monthly: "Mensal", annual: "Anual" };
/** Length used to price the time left of a period: 30 days for a month, 365 for a year. */
const MONTH_SECONDS = 30 * 86_400;
const YEAR_SECONDS = 365 * 86_400;
/** Smallest charge for an upgrade, so a change near the end of a period still makes a valid order. */
const MINIMUM_CHARGE_CENTS = 100;

export interface Plan {
  id: string;
  months: number;
  priceCents: number;
}

export interface Running {
  plan: string;
  devices: number;
  currentPeriodEnd: number;
}

/**
 * What a purchase costs now.
 * - new: no subscription running; a whole period from the payment.
 * - renewal: same plan and devices; a whole period added to the end of the current one.
 * - upgrade: the difference to a larger plan. More devices on the same plan pay the extra devices for the time
 *   left and keep the end date; monthly to annual pays the year minus the value of the time left, and the year
 *   starts at the payment.
 * Smaller plans (fewer devices, annual to monthly) only at the end of the period, or through support.
 */
export interface Quote {
  kind: "new" | "renewal" | "upgrade";
  amountCents: number;
  fullCents: number;
  creditCents: number;
  keepsEnd: boolean;
  from: Running | null;
}

export function quote(plans: Plan[], running: Running | null, plan: Plan, devices: number, now: number): Quote | "downgrade" | "plan_change" {
  const full = totalCents(plan.priceCents, devices);
  if (!running || running.currentPeriodEnd <= now) {
    return { kind: "new", amountCents: full, fullCents: full, creditCents: 0, keepsEnd: false, from: null };
  }
  if (running.plan === plan.id && running.devices === devices) {
    return { kind: "renewal", amountCents: full, fullCents: full, creditCents: 0, keepsEnd: false, from: running };
  }
  const current = plans.find((item) => item.id === running.plan);
  if (!current || devices < running.devices || plan.months < current.months) return "downgrade";
  const remaining = running.currentPeriodEnd - now;
  const currentTotal = totalCents(current.priceCents, running.devices);
  if (plan.id === current.id) {
    const difference = Math.round(((full - currentTotal) * remaining) / periodSeconds(plan));
    return { kind: "upgrade", amountCents: Math.max(MINIMUM_CHARGE_CENTS, difference), fullCents: full, creditCents: 0, keepsEnd: true, from: running };
  }
  const credit = Math.round((currentTotal * remaining) / periodSeconds(current));
  // Months renewed far ahead can be worth more than the new plan: support handles that case.
  if (credit >= full) return "plan_change";
  return { kind: "upgrade", amountCents: Math.max(MINIMUM_CHARGE_CENTS, full - credit), fullCents: full, creditCents: credit, keepsEnd: false, from: running };
}

interface Purchase {
  id: string;
  customerId: string;
  plan: string;
  devices: number;
  amountCents: number;
  providerOrderId: string | null;
  months: number;
  liveMode: number;
  kind: string;
  fromPlan: string | null;
  fromDevices: number | null;
  baseEnd: number | null;
}

interface ProviderOrder {
  id?: unknown;
  status?: unknown;
  status_detail?: unknown;
  external_reference?: unknown;
  total_amount?: unknown;
  currency?: unknown;
  checkout_url?: unknown;
}

/** Total in cents: price × devices, with the discount from 2 devices, rounded once. */
export function totalCents(priceCents: number, devices: number): number {
  const percent = devices >= DISCOUNT_FROM_DEVICES ? 100 - DISCOUNT_PERCENT : 100;
  return Math.round((priceCents * devices * percent) / 100);
}

export async function listPlans(env: Env, request: Request): Promise<Response> {
  const customer = await currentCustomer(env, request);
  return json({
    mode: paymentMode(env),
    available: Boolean(env.MERCADOPAGO_ACCESS_TOKEN) && (customer === null || mayBuy(env, customer.email)),
    discountPercent: DISCOUNT_PERCENT,
    discountFromDevices: DISCOUNT_FROM_DEVICES,
    maximumDevices: MAXIMUM_DEVICES,
    plans: await readPlans(env)
  });
}

/** The price the page shows before buying; the checkout computes it again. */
export async function quoteCheckout(env: Env, request: Request): Promise<Response> {
  const customer = await currentCustomer(env, request);
  if (!customer) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  const url = new URL(request.url);
  const devices = Number(url.searchParams.get("devices"));
  const { plan, price } = await priceFor(env, customer.id, url.searchParams.get("plan"), devices);
  return json({
    kind: price.kind, plan: plan.id, devices, amountCents: price.amountCents, fullCents: price.fullCents,
    creditCents: price.creditCents, keepsEnd: price.keepsEnd, currentPeriodEnd: price.from?.currentPeriodEnd ?? null
  });
}

async function priceFor(env: Env, customerId: string, planId: unknown, devices: unknown): Promise<{ plan: Plan; price: Quote }> {
  const plans = await readPlans(env);
  const plan = plans.find((item) => item.id === planId);
  if (!plan) throw new HttpError(400, "invalid_plan", "Plano inválido.");
  if (typeof devices !== "number" || !Number.isInteger(devices) || devices < 1 || devices > MAXIMUM_DEVICES) {
    throw new HttpError(400, "invalid_devices", `Escolha de 1 a ${MAXIMUM_DEVICES} dispositivos.`);
  }
  const running = await env.DB.prepare(
    "SELECT plan, devices, current_period_end AS currentPeriodEnd FROM subscriptions WHERE customer_id = ?1 AND status = 'active'"
  ).bind(customerId).first<Running>();
  const price = quote(plans, running, plan, devices, nowSeconds());
  if (price === "downgrade") {
    throw new HttpError(409, "downgrade", "Para reduzir o plano ou os dispositivos, espere o fim do período ou fale com o suporte.");
  }
  if (price === "plan_change") throw new HttpError(409, "plan_change", "Para mudar o plano, fale com o suporte.");
  return { plan, price };
}

export async function startCheckout(env: Env, request: Request, address: string): Promise<Response> {
  const customer = await currentCustomer(env, request);
  if (!customer) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  const token = requireToken(env);
  if (!mayBuy(env, customer.email)) throw new HttpError(503, "payment_unavailable", "Compras indisponíveis no momento.");
  const body = await readBody(request);
  const devices = body.devices as number;
  const { plan, price } = await priceFor(env, customer.id, body.plan, body.devices);
  const now = nowSeconds();
  const purchaseId = crypto.randomUUID();
  const amount = price.amountCents;
  const upgrade = price.kind === "upgrade" ? price.from : null;
  // The hourly limit is checked in the same statement, so parallel requests cannot pass it together.
  const inserted = await env.DB.prepare(
    `INSERT INTO purchases (id, customer_id, plan, devices, amount_cents, status, live_mode, created_at, kind, from_plan, from_devices, base_end)
     SELECT ?1, ?2, ?3, ?4, ?5, 'created', ?6, ?7, ?10, ?11, ?12, ?13
     WHERE (SELECT COUNT(*) FROM purchases WHERE customer_id = ?2 AND created_at > ?8) < ?9`
  ).bind(purchaseId, customer.id, plan.id, devices, amount, liveFlag(env), now, now - 3600, OPEN_CHECKOUTS_PER_HOUR,
    upgrade ? "upgrade" : "period", upgrade?.plan ?? null, upgrade?.devices ?? null, upgrade?.currentPeriodEnd ?? null).run();
  if (inserted.meta.changes !== 1) {
    throw new HttpError(429, "too_many_checkouts", "Muitas compras abertas. Espere um pouco ou conclua a anterior.");
  }

  const back = `${new URL(request.url).origin}/conta?retorno=pagamento`;
  const cancel = env.DB.prepare("UPDATE purchases SET status = 'canceled' WHERE id = ?1").bind(purchaseId);
  const response = await callProvider(env, token, "POST", "/v1/orders", {
    type: "online",
    processing_mode: "manual",
    total_amount: money(amount),
    external_reference: purchaseId,
    expiration_time: "P3D",
    // In test mode the payer is Mercado Pago's test buyer, so a real e-mail is never mixed with test users.
    payer: { email: paymentMode(env) === "test" && env.PAYMENT_TEST_PAYER_EMAIL ? env.PAYMENT_TEST_PAYER_EMAIL : customer.email },
    items: [{
      title: `DeskLume ${upgrade ? "– mudança para " : ""}${PLAN_NAMES[plan.id]} – ${devices} dispositivo${devices > 1 ? "s" : ""}`,
      unit_price: money(amount),
      quantity: 1
    }],
    config: { online: { success_url: back, failure_url: back, pending_url: back, auto_return: "all" } }
  }, purchaseId).catch(async (error: unknown) => {
    await cancel.run();
    throw error;
  });
  const orderId = typeof response.id === "string" ? response.id : "";
  const checkoutUrl = typeof response.checkout_url === "string" ? response.checkout_url : "";
  if (!/^[A-Za-z0-9_-]{1,64}$/.test(orderId) || !isProviderPage(checkoutUrl)) {
    await cancel.run();
    throw new HttpError(502, "payment_unavailable", "O pagamento não está disponível agora. Tente de novo.");
  }
  const saved = await env.DB.prepare("UPDATE purchases SET provider_order_id = ?2 WHERE id = ?1 AND status = 'created'")
    .bind(purchaseId, orderId).run();
  if (saved.meta.changes !== 1) throw new HttpError(502, "payment_unavailable", "O pagamento não está disponível agora. Tente de novo.");
  await recordAudit(env, address, customer.id, "checkout", "created");
  return json({ checkoutUrl, amountCents: amount, kind: price.kind });
}

/**
 * Called by the page when the customer comes back from Mercado Pago. It takes no ids from the page: it checks this
 * customer's own open purchases with Mercado Pago.
 */
export async function confirmCheckout(env: Env, request: Request, address: string): Promise<Response> {
  const customer = await currentCustomer(env, request);
  if (!customer) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  const token = requireToken(env);
  const now = nowSeconds();
  const open = await openPurchases(env, "p.customer_id = ?1 AND (p.checked_at IS NULL OR p.checked_at < ?2)", [customer.id, now - RECHECK_SECONDS], 5);
  let result = open.length > 0 ? "pending" : "none";
  let failure: unknown = null;
  for (const purchase of open) {
    try {
      const outcome = await checkPurchase(env, token, purchase, address);
      if (outcome === "paid") result = "paid";
      else if (outcome === "not_granted" && result !== "paid") result = "not_granted";
    } catch (error) {
      failure = error;
    }
  }
  if (failure && result === "pending") throw failure;
  return json({ result });
}

/**
 * Daily cron: orders paid later (Pix, boleto) are granted. Open purchases are checked least recently checked first,
 * and close only when Mercado Pago says so; only after 30 days without an answer are they given up.
 */
export async function reconcilePurchases(env: Env, now: number): Promise<void> {
  if (!env.MERCADOPAGO_ACCESS_TOKEN) return;
  const open = await openPurchases(env, "1 = 1", [], 50, "p.checked_at ASC, p.created_at ASC");
  for (const purchase of open) {
    try {
      await checkPurchase(env, env.MERCADOPAGO_ACCESS_TOKEN, purchase, "");
    } catch (error) {
      console.error("purchase_check_failed", { reason: error instanceof Error ? error.message : "unknown" });
    }
  }
  const abandoned = await env.DB.prepare("UPDATE purchases SET status = 'expired' WHERE status = 'created' AND created_at < ?1 RETURNING customer_id AS customerId")
    .bind(now - GIVE_UP_SECONDS).all<{ customerId: string }>();
  for (const row of abandoned.results) await recordAudit(env, "", row.customerId, "purchase", "expired_unconfirmed");
}

async function checkPurchase(env: Env, token: string, purchase: Purchase, address: string): Promise<"paid" | "pending" | "not_granted" | "closed"> {
  const now = nowSeconds();
  if (!purchase.providerOrderId) {
    // The order may still be on its way (the call takes up to 10 s): only close it well after that.
    await env.DB.prepare("UPDATE purchases SET status = 'canceled', checked_at = ?2 WHERE id = ?1 AND status = 'created' AND created_at < ?3")
      .bind(purchase.id, now, now - ORDER_CALL_GRACE_SECONDS).run();
    return "pending";
  }
  const order = await callProvider(env, token, "GET", `/v1/orders/${encodeURIComponent(purchase.providerOrderId)}`);
  await env.DB.prepare("UPDATE purchases SET checked_at = ?2 WHERE id = ?1").bind(purchase.id, now).run();
  const matches = order.id === purchase.providerOrderId
    && order.external_reference === purchase.id
    && cents(order.total_amount) === purchase.amountCents
    && (order.currency === undefined || order.currency === "BRL");
  if (!matches) {
    console.error("purchase_mismatch", { purchase: purchase.id });
    return "pending";
  }
  if (order.status === "canceled" || order.status === "expired") {
    await env.DB.prepare("UPDATE purchases SET status = ?2 WHERE id = ?1 AND status = 'created'").bind(purchase.id, order.status).run();
    return "closed";
  }
  if (order.status !== "processed" || order.status_detail !== "accredited") return "pending";
  // A test payment never grants anything where real payments are taken, and the other way round.
  if (purchase.liveMode !== liveFlag(env)) {
    console.error("purchase_mode_mismatch", { purchase: purchase.id });
    return "pending";
  }
  return await grant(env, purchase, address, now);
}

/**
 * Marks the purchase paid and extends the subscription in one transaction. The nonce makes the subscription
 * statements run only for the confirmation that changed the purchase, so a period is granted once.
 */
async function grant(env: Env, purchase: Purchase, address: string, now: number): Promise<"paid" | "not_granted"> {
  const nonce = crypto.randomUUID();
  const months = `+${purchase.months} months`;
  const mine = "EXISTS (SELECT 1 FROM purchases WHERE id = ?1 AND grant_nonce = ?2)";
  const markPaid = env.DB.prepare("UPDATE purchases SET status = 'paid', paid_at = ?3, grant_nonce = ?2 WHERE id = ?1 AND status = 'created'")
    .bind(purchase.id, nonce, now);
  // An upgrade applies only to the subscription it was priced against, still running.
  const statements = purchase.kind === "upgrade" ? [markPaid, env.DB.prepare(
    `UPDATE subscriptions SET plan = ?4, devices = ?5, provider_reference = ?7, updated_at = ?6,
       current_period_end = CASE WHEN ?4 = ?9 THEN current_period_end ELSE unixepoch(?6, 'unixepoch', ?8) END
     WHERE customer_id = ?3 AND status = 'active' AND plan = ?9 AND devices = ?10 AND current_period_end = ?11
       AND current_period_end > ?6 AND ${mine}`
  ).bind(purchase.id, nonce, purchase.customerId, purchase.plan, purchase.devices, now, purchase.providerOrderId, months,
    purchase.fromPlan, purchase.fromDevices, purchase.baseEnd)] : [markPaid,
    // An active subscription is renewed when it is the same plan, or replaced by the new one once it has ended.
    env.DB.prepare(
      `UPDATE subscriptions SET plan = ?4, devices = ?5, provider_reference = ?7, updated_at = ?6,
         current_period_end = unixepoch(MAX(current_period_end, ?6), 'unixepoch', ?8)
       WHERE customer_id = ?3 AND status = 'active' AND (current_period_end <= ?6 OR (plan = ?4 AND devices = ?5)) AND ${mine}`
    ).bind(purchase.id, nonce, purchase.customerId, purchase.plan, purchase.devices, now, purchase.providerOrderId, months),
    env.DB.prepare(
      `INSERT INTO subscriptions (id, customer_id, plan, devices, status, current_period_end, provider, provider_reference, created_at, updated_at)
       SELECT ?9, ?3, ?4, ?5, 'active', unixepoch(?6, 'unixepoch', ?8), 'mercadopago', ?7, ?6, ?6
       WHERE ${mine} AND NOT EXISTS (SELECT 1 FROM subscriptions WHERE customer_id = ?3 AND status = 'active')`
    ).bind(purchase.id, nonce, purchase.customerId, purchase.plan, purchase.devices, now, purchase.providerOrderId, months, crypto.randomUUID())
  ];
  const results = await env.DB.batch(statements);
  if (results[0]?.meta.changes !== 1) return "paid";
  const granted = (results[1]?.meta.changes ?? 0) + (results[2]?.meta.changes ?? 0) === 1;
  // Paid while a different plan was still running: recorded for support, never lost.
  await recordAudit(env, address, purchase.customerId, "purchase", granted ? "paid" : "paid_not_granted");
  return granted ? "paid" : "not_granted";
}

function periodSeconds(plan: Plan): number {
  return plan.months >= 12 ? YEAR_SECONDS : plan.months * MONTH_SECONDS;
}

async function openPurchases(env: Env, where: string, values: unknown[], limit: number, order = "p.created_at DESC"): Promise<Purchase[]> {
  const { results } = await env.DB.prepare(
    `SELECT p.id AS id, p.customer_id AS customerId, p.plan AS plan, p.devices AS devices, p.amount_cents AS amountCents,
            p.provider_order_id AS providerOrderId, pl.months AS months, p.live_mode AS liveMode, p.kind AS kind,
            p.from_plan AS fromPlan, p.from_devices AS fromDevices, p.base_end AS baseEnd
     FROM purchases p JOIN plans pl ON pl.id = p.plan
     WHERE p.status = 'created' AND p.live_mode = ${liveFlag(env)} AND (${where}) ORDER BY ${order} LIMIT ${limit}`
  ).bind(...values).all<Purchase>();
  return results;
}

async function readPlans(env: Env): Promise<Plan[]> {
  const { results } = await env.DB.prepare("SELECT id, months, price_cents AS priceCents FROM plans ORDER BY months")
    .all<Plan>();
  return results;
}

async function callProvider(env: Env, token: string, method: string, path: string, body?: unknown, idempotencyKey?: string): Promise<ProviderOrder> {
  const headers: Record<string, string> = { authorization: `Bearer ${token}` };
  if (body !== undefined) headers["content-type"] = "application/json";
  if (idempotencyKey) headers["x-idempotency-key"] = idempotencyKey;
  let response: Response;
  try {
    response = await fetch(`${env.MERCADOPAGO_API_BASE ?? DEFAULT_API_BASE}${path}`, {
      method,
      headers,
      body: body === undefined ? null : JSON.stringify(body),
      signal: AbortSignal.timeout(PROVIDER_TIMEOUT_MS)
    });
  } catch {
    throw new HttpError(502, "payment_unavailable", "O pagamento não está disponível agora. Tente de novo.");
  }
  if (!response.ok) {
    // Only the status: the provider's answer may contain the customer's data.
    console.error("payment_provider_error", { status: response.status, method });
    throw new HttpError(502, "payment_unavailable", "O pagamento não está disponível agora. Tente de novo.");
  }
  const data = await response.json<unknown>().catch(() => null);
  if (typeof data !== "object" || data === null) throw new HttpError(502, "payment_unavailable", "Resposta inválida do pagamento.");
  return data as ProviderOrder;
}

function isProviderPage(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === "https:" && /(^|\.)mercadopago\.com(\.br)?$/.test(url.hostname);
  } catch {
    return false;
  }
}

function requireToken(env: Env): string {
  if (!env.MERCADOPAGO_ACCESS_TOKEN) throw new HttpError(503, "payment_unavailable", "Compras indisponíveis no momento.");
  return env.MERCADOPAGO_ACCESS_TOKEN;
}

/**
 * Who may buy. While PAYMENT_TEST_EMAILS (a Worker secret) lists e-mails, only those may buy, in any mode: used
 * to try real payments at a test price before opening. In production in test mode, only listed e-mails may buy,
 * so nobody gets a real subscription with Mercado Pago's public test cards.
 */
function mayBuy(env: Env, email: string): boolean {
  const allowed = (env.PAYMENT_TEST_EMAILS ?? "").split(",").map((item) => item.trim().toLowerCase()).filter(Boolean);
  if (allowed.length > 0) return allowed.includes(email.toLowerCase());
  return paymentMode(env) === "live" || env.APP_ENV !== "production";
}

function liveFlag(env: Env): number {
  return paymentMode(env) === "live" ? 1 : 0;
}

/** Mercado Pago amounts ("69.00", "69", 69) in cents; NaN when not a number. */
function cents(value: unknown): number {
  const number = typeof value === "number" ? value : typeof value === "string" && /^\d+(\.\d{1,2})?$/.test(value) ? Number(value) : Number.NaN;
  return Number.isFinite(number) ? Math.round(number * 100) : Number.NaN;
}

function paymentMode(env: Env): "live" | "test" {
  return env.PAYMENT_MODE === "live" ? "live" : "test";
}

function money(cents: number): string {
  return (cents / 100).toFixed(2);
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}
