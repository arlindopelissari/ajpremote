import { env } from "cloudflare:workers";
import { createExecutionContext, waitOnExecutionContext } from "cloudflare:test";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import worker from "../src/index";
import { testOutbox } from "../src/mailer";
import { quote, reconcilePurchases, totalCents, type Plan } from "../src/payments";
import type { Env } from "../src/env";

const origin = "https://remote.example.com";
let sequence = 0;

interface Client { address: string; cookie: string | null }

interface Order {
  id: string;
  status: string;
  status_detail: string;
  external_reference: string;
  total_amount: string;
  currency: string;
}

/** Stands in for Mercado Pago: keeps the orders created and answers GET /v1/orders/{id}. */
class FakeProvider {
  orders = new Map<string, Order>();
  requests: { method: string; path: string; headers: Headers; body: unknown }[] = [];
  checkoutHost = "https://www.mercadopago.com.br";
  failNext = false;

  async handle(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    const url = new URL(typeof input === "string" ? input : input instanceof URL ? input.href : input.url);
    expect(url.origin).toBe("https://mp.test");
    const method = init?.method ?? "GET";
    const body = typeof init?.body === "string" ? JSON.parse(init.body) as Record<string, unknown> : null;
    this.requests.push({ method, path: url.pathname, headers: new Headers(init?.headers), body });
    if (this.failNext) {
      this.failNext = false;
      return new Response("{}", { status: 500 });
    }
    if (method === "POST" && url.pathname === "/v1/orders" && body) {
      const id = `ORDTST${crypto.randomUUID().replaceAll("-", "").slice(0, 20)}`;
      this.orders.set(id, {
        id, status: "action_required", status_detail: "waiting_payment",
        external_reference: String(body.external_reference), total_amount: String(body.total_amount), currency: "BRL"
      });
      return Response.json({ id, checkout_url: `${this.checkoutHost}/checkout/v1/redirect?order=${id}` });
    }
    const order = this.orders.get(url.pathname.replace("/v1/orders/", ""));
    return order ? Response.json(order) : new Response("{}", { status: 404 });
  }

  pay(id: string): void {
    const order = this.orders.get(id);
    if (!order) throw new Error("sem pedido");
    order.status = "processed";
    order.status_detail = "accredited";
  }

  lastOrderId(): string {
    return [...this.orders.keys()].at(-1) ?? "";
  }
}

let provider: FakeProvider;

function client(): Client {
  sequence++;
  return { address: `203.0.${Math.floor(sequence / 250)}.${sequence % 250}`, cookie: null };
}

async function call(who: Client, path: string, body?: unknown, headers: Record<string, string> = {}, target: Env = env): Promise<Response> {
  const requestHeaders = new Headers({ "cf-connecting-ip": who.address, ...headers });
  if (who.cookie) requestHeaders.set("cookie", who.cookie);
  if (body !== undefined) {
    requestHeaders.set("content-type", "application/json");
    if (!("origin" in headers)) requestHeaders.set("origin", origin);
  }
  const request = new Request(`${origin}${path}`, {
    method: body === undefined ? "GET" : "POST",
    headers: requestHeaders,
    body: body === undefined ? null : JSON.stringify(body)
  });
  const context = createExecutionContext();
  const response = await worker.fetch(request, target, context);
  await waitOnExecutionContext(context);
  const setCookie = response.headers.get("set-cookie");
  if (setCookie) {
    const value = setCookie.split(";")[0] ?? "";
    who.cookie = value.endsWith("=") ? null : value;
  }
  return response;
}

let lastEmail = "";

async function signedInCustomer(): Promise<Client> {
  sequence++;
  const email = `compra${sequence}@exemplo.com.br`;
  lastEmail = email;
  const who = client();
  expect((await call(who, "/v1/account/register", { name: "Ana", email, password: "senha-forte-123" })).status).toBe(202);
  const mail = testOutbox.find((item) => item.to === email);
  const token = mail?.text.match(/#confirmar=([0-9a-f]{64})/)?.[1];
  expect((await call(who, "/v1/account/verify", { token })).status).toBe(200);
  expect((await call(who, "/v1/account/login", { email, password: "senha-forte-123" })).status).toBe(200);
  return who;
}

async function subscriptionOf(who: Client): Promise<{ plan: string; devices: number; status: string; currentPeriodEnd: number } | null> {
  const response = await call(who, "/v1/account/me");
  return (await response.json<{ subscription: never }>()).subscription;
}

async function checkout(who: Client, plan: string, devices: number): Promise<Response> {
  return await call(who, "/v1/account/checkout", { plan, devices });
}

describe("buying a subscription", () => {
  beforeEach(() => {
    testOutbox.length = 0;
    provider = new FakeProvider();
    vi.spyOn(globalThis, "fetch").mockImplementation((input, init) => provider.handle(input, init));
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("computes totals with the discount from two devices", () => {
    expect(totalCents(6900, 1)).toBe(6900);
    expect(totalCents(6900, 2)).toBe(13386);
    expect(totalCents(6900, 3)).toBe(20079);
    expect(totalCents(59900, 1)).toBe(59900);
    expect(totalCents(59900, 2)).toBe(116206);
    expect(totalCents(59900, 5)).toBe(290515);
  });

  it("lists the plans from the database", async () => {
    const response = await call(client(), "/v1/account/plans");
    expect(response.status).toBe(200);
    expect(await response.json()).toMatchObject({
      mode: "test", available: true, discountPercent: 3, discountFromDevices: 2, maximumDevices: 50,
      plans: [{ id: "monthly", months: 1, priceCents: 6900 }, { id: "annual", months: 12, priceCents: 59900 }]
    });
  });

  it("creates the order on the server with our price and grants the period only after Mercado Pago confirms it", async () => {
    const who = await signedInCustomer();
    const started = await checkout(who, "monthly", 2);
    expect(started.status).toBe(200);
    const { checkoutUrl, amountCents } = await started.json<{ checkoutUrl: string; amountCents: number }>();
    expect(amountCents).toBe(13386);
    expect(checkoutUrl).toMatch(/^https:\/\/www\.mercadopago\.com\.br\//);

    const sent = provider.requests[0];
    expect(sent?.method).toBe("POST");
    expect(sent?.headers.get("authorization")).toBe("Bearer TEST-token");
    expect(sent?.headers.get("x-idempotency-key")).toMatch(/^[0-9a-f-]{36}$/);
    expect(sent?.body).toMatchObject({
      type: "online", processing_mode: "manual", total_amount: "133.86",
      external_reference: sent?.headers.get("x-idempotency-key"),
      items: [{ unit_price: "133.86", quantity: 1, title: "DeskLume Mensal – 2 dispositivos" }],
      config: { online: { success_url: `${origin}/conta?retorno=pagamento`, auto_return: "all" } }
    });

    // Coming back before paying grants nothing.
    const pending = await call(who, "/v1/account/checkout/confirm", {});
    expect(await pending.json()).toEqual({ result: "pending" });
    expect(await subscriptionOf(who)).toBeNull();

    provider.pay(provider.lastOrderId());
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    const paid = await call(who, "/v1/account/checkout/confirm", {});
    expect(await paid.json()).toEqual({ result: "paid" });
    const subscription = await subscriptionOf(who);
    expect(subscription).toMatchObject({ plan: "monthly", devices: 2, status: "active" });
    const invoices = (await (await call(who, "/v1/account/me")).json<{ invoices: unknown[] }>()).invoices;
    expect(invoices).toEqual([expect.objectContaining({ plan: "monthly", devices: 2, kind: "period", amountCents: 13386, status: "paid" })]);
    const now = Math.floor(Date.now() / 1000);
    expect(subscription!.currentPeriodEnd).toBeGreaterThan(now + 27 * 86400);
    expect(subscription!.currentPeriodEnd).toBeLessThan(now + 32 * 86400);

    // Confirming again (or twice at once) grants nothing more.
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    await Promise.all([call(who, "/v1/account/checkout/confirm", {}), call(who, "/v1/account/checkout/confirm", {})]);
    expect((await subscriptionOf(who))?.currentPeriodEnd).toBe(subscription!.currentPeriodEnd);
  });

  it("extends the same plan from the end of the current period", async () => {
    const who = await signedInCustomer();
    await checkout(who, "annual", 1);
    provider.pay(provider.lastOrderId());
    await call(who, "/v1/account/checkout/confirm", {});
    const first = (await subscriptionOf(who))!.currentPeriodEnd;

    await checkout(who, "annual", 1);
    provider.pay(provider.lastOrderId());
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    await call(who, "/v1/account/checkout/confirm", {});
    const second = (await subscriptionOf(who))!.currentPeriodEnd;
    expect(second - first).toBeGreaterThan(364 * 86400);
    expect(second - first).toBeLessThan(367 * 86400);
  });

  it("prices upgrades as the difference and refuses smaller plans", () => {
    const plans: Plan[] = [{ id: "monthly", months: 1, priceCents: 6900 }, { id: "annual", months: 12, priceCents: 59900 }];
    const [monthly, annual] = plans as [Plan, Plan];
    const now = 1_000_000_000;
    const halfMonth = { plan: "monthly", devices: 1, currentPeriodEnd: now + 15 * 86400 };
    // Same plan, 1 → 3 devices with half the month left: (20079 − 6900) / 2.
    expect(quote(plans, halfMonth, monthly, 3, now)).toMatchObject({ kind: "upgrade", amountCents: 6590, keepsEnd: true });
    // Monthly → annual: the year minus the half month left (3450).
    expect(quote(plans, halfMonth, annual, 1, now)).toMatchObject({ kind: "upgrade", amountCents: 56450, creditCents: 3450, keepsEnd: false });
    expect(quote(plans, halfMonth, monthly, 1, now)).toMatchObject({ kind: "renewal", amountCents: 6900 });
    expect(quote(plans, null, annual, 2, now)).toMatchObject({ kind: "new", amountCents: 116206 });
    expect(quote(plans, { ...halfMonth, currentPeriodEnd: now - 1 }, annual, 1, now)).toMatchObject({ kind: "new" });
    expect(quote(plans, { ...halfMonth, devices: 3 }, monthly, 2, now)).toBe("downgrade");
    expect(quote(plans, { plan: "annual", devices: 1, currentPeriodEnd: now + 86400 * 100 }, monthly, 5, now)).toBe("downgrade");
    // Near the end the difference still makes a valid order.
    expect(quote(plans, { ...halfMonth, currentPeriodEnd: now + 60 }, monthly, 2, now)).toMatchObject({ amountCents: 100 });
    // Months renewed far ahead worth more than a year: support.
    expect(quote(plans, { ...halfMonth, currentPeriodEnd: now + 400 * 86400 }, annual, 1, now)).toBe("plan_change");
  });

  it("charges the difference for more devices and keeps the end date", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    provider.pay(provider.lastOrderId());
    await call(who, "/v1/account/checkout/confirm", {});
    const before = (await subscriptionOf(who))!;

    const quoted = await (await call(who, "/v1/account/quote?plan=monthly&devices=3")).json<{ kind: string; amountCents: number; keepsEnd: boolean }>();
    expect(quoted.kind).toBe("upgrade");
    expect(quoted.keepsEnd).toBe(true);
    expect(quoted.amountCents).toBeGreaterThan(13000);
    expect(quoted.amountCents).toBeLessThanOrEqual(20079 - 6900 + 500);

    const started = await (await checkout(who, "monthly", 3)).json<{ amountCents: number; kind: string }>();
    expect(started.kind).toBe("upgrade");
    expect(provider.requests.at(-1)?.body).toMatchObject({ items: [{ title: "DeskLume – mudança para Mensal – 3 dispositivos" }] });
    provider.pay(provider.lastOrderId());
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    expect(await (await call(who, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "paid" });
    expect(await subscriptionOf(who)).toMatchObject({ plan: "monthly", devices: 3, currentPeriodEnd: before.currentPeriodEnd });
  });

  it("moves from monthly to annual with the time left as credit, starting the year at the payment", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    provider.pay(provider.lastOrderId());
    await call(who, "/v1/account/checkout/confirm", {});
    const started = await (await checkout(who, "annual", 1)).json<{ amountCents: number; kind: string }>();
    expect(started.kind).toBe("upgrade");
    expect(started.amountCents).toBeLessThan(59900);
    // A calendar month can have 31 days: up to 31/30 of the monthly price as credit.
    expect(started.amountCents).toBeGreaterThanOrEqual(59900 - Math.ceil(6900 * 31 / 30));
    provider.pay(provider.lastOrderId());
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    await call(who, "/v1/account/checkout/confirm", {});
    const after = (await subscriptionOf(who))!;
    const now = Math.floor(Date.now() / 1000);
    expect(after).toMatchObject({ plan: "annual", devices: 1 });
    expect(after.currentPeriodEnd - now).toBeGreaterThan(364 * 86400);
    expect(after.currentPeriodEnd - now).toBeLessThan(367 * 86400);
  });

  it("refuses smaller plans and does not apply an upgrade priced against a subscription that changed", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 2);
    provider.pay(provider.lastOrderId());
    await call(who, "/v1/account/checkout/confirm", {});
    const smaller = await checkout(who, "monthly", 1);
    expect(smaller.status).toBe(409);
    expect(await smaller.json()).toMatchObject({ code: "downgrade" });
    expect((await call(who, "/v1/account/quote?plan=monthly&devices=1")).status).toBe(409);

    // Upgrade started, then the subscription is renewed before it is paid: the upgrade is kept for support.
    await checkout(who, "monthly", 4);
    const upgradeOrder = provider.lastOrderId();
    await checkout(who, "monthly", 2);
    provider.pay(provider.lastOrderId());
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    await call(who, "/v1/account/checkout/confirm", {});
    provider.pay(upgradeOrder);
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    expect(await (await call(who, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "not_granted" });
    expect(await subscriptionOf(who)).toMatchObject({ devices: 2 });
  });

  it("does not trust an order whose amount or reference differ from ours", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    const order = provider.orders.get(provider.lastOrderId())!;
    provider.pay(order.id);
    order.total_amount = "1.00";
    expect(await (await call(who, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "pending" });
    order.total_amount = "69.00";
    order.external_reference = "outra-compra";
    await env.DB.prepare("UPDATE purchases SET checked_at = NULL").run();
    expect(await (await call(who, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "pending" });
    expect(await subscriptionOf(who)).toBeNull();
  });

  it("never confirms another customer's purchase", async () => {
    const buyer = await signedInCustomer();
    const other = await signedInCustomer();
    await checkout(buyer, "monthly", 1);
    provider.pay(provider.lastOrderId());
    expect(await (await call(other, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "none" });
    expect(await subscriptionOf(other)).toBeNull();
  });

  it("validates the request and requires a session from this site", async () => {
    const who = await signedInCustomer();
    expect((await checkout(who, "lifetime", 1)).status).toBe(400);
    expect((await checkout(who, "monthly", 0)).status).toBe(400);
    expect((await checkout(who, "monthly", 51)).status).toBe(400);
    expect((await checkout(who, "monthly", 1.5)).status).toBe(400);
    expect((await call(client(), "/v1/account/checkout", { plan: "monthly", devices: 1 })).status).toBe(401);
    expect((await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, { origin: "https://evil.example" })).status).toBe(403);
    expect(provider.requests).toHaveLength(0);
  });

  it("refuses a checkout address outside Mercado Pago and reports provider failures", async () => {
    const who = await signedInCustomer();
    provider.checkoutHost = "https://mercadopago.com.br.evil.example";
    expect((await checkout(who, "monthly", 1)).status).toBe(502);
    provider.checkoutHost = "https://www.mercadopago.com.br";
    provider.failNext = true;
    expect((await checkout(who, "monthly", 1)).status).toBe(502);
    const statuses = await env.DB.prepare(
      "SELECT status FROM purchases WHERE provider_order_id IS NULL"
    ).all<{ status: string }>();
    expect(statuses.results.map((row) => row.status)).toEqual(["canceled", "canceled"]);
  });

  it("grants Pix paid later through the daily reconciliation", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    provider.pay(provider.lastOrderId());
    await reconcilePurchases(env, Math.floor(Date.now() / 1000));
    expect(await subscriptionOf(who)).toMatchObject({ plan: "monthly", devices: 1, status: "active" });
  });

  it("accepts the amount in other number formats", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    const order = provider.orders.get(provider.lastOrderId())!;
    provider.pay(order.id);
    (order as unknown as { total_amount: unknown }).total_amount = 69;
    expect(await (await call(who, "/v1/account/checkout/confirm", {})).json()).toEqual({ result: "paid" });
  });

  it("keeps checking a purchase paid days later instead of expiring it", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    const id = provider.lastOrderId();
    const now = Math.floor(Date.now() / 1000);
    await env.DB.prepare("UPDATE purchases SET created_at = ?2 WHERE provider_order_id = ?1").bind(id, now - 5 * 86400).run();
    await reconcilePurchases(env, now);
    expect((await env.DB.prepare("SELECT status FROM purchases WHERE provider_order_id = ?1").bind(id).first<{ status: string }>())?.status).toBe("created");
    provider.pay(id);
    await reconcilePurchases(env, now);
    expect(await subscriptionOf(who)).toMatchObject({ status: "active" });
  });

  it("gives up on a purchase only after 30 days, and on one without order only after the grace time", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    const id = provider.lastOrderId();
    const now = Math.floor(Date.now() / 1000);
    await env.DB.prepare("UPDATE purchases SET created_at = ?2 WHERE provider_order_id = ?1").bind(id, now - 31 * 86400).run();
    await reconcilePurchases(env, now);
    expect((await env.DB.prepare("SELECT status FROM purchases WHERE provider_order_id = ?1").bind(id).first<{ status: string }>())?.status).toBe("expired");

    // An order still being created (no provider id yet) is not canceled by a confirmation in the meantime.
    const customer = await env.DB.prepare("SELECT customer_id AS id FROM purchases WHERE provider_order_id = ?1").bind(id).first<{ id: string }>();
    await env.DB.prepare("INSERT INTO purchases (id, customer_id, plan, devices, amount_cents, status, live_mode, created_at) VALUES ('em-andamento', ?1, 'monthly', 1, 6900, 'created', 0, ?2)")
      .bind(customer!.id, now).run();
    await call(who, "/v1/account/checkout/confirm", {});
    expect((await env.DB.prepare("SELECT status FROM purchases WHERE id = 'em-andamento'").first<{ status: string }>())?.status).toBe("created");
  });

  it("in production, test payments are open only to the listed e-mails and never grant a live purchase", async () => {
    const who = await signedInCustomer();
    const production = { ...env, APP_ENV: "production" } as Env;
    const plans = await (await call(who, "/v1/account/plans", undefined, {}, production)).json<{ available: boolean }>();
    expect(plans.available).toBe(false);
    expect((await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, {}, production)).status).toBe(503);
    expect(provider.requests).toHaveLength(0);

    const tester = { ...production, PAYMENT_TEST_EMAILS: ` outra@exemplo.com.br, ${lastEmail.toUpperCase()} `, PAYMENT_TEST_PAYER_EMAIL: "test_user_1@testuser.com" } as Env;
    expect((await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, {}, tester)).status).toBe(200);
    expect(provider.requests.at(-1)?.body).toMatchObject({ payer: { email: "test_user_1@testuser.com" } });

    // The same test purchase checked by a server taking real payments grants nothing.
    provider.pay(provider.lastOrderId());
    const live = { ...tester, PAYMENT_MODE: "live" } as Env;
    expect(await (await call(who, "/v1/account/checkout/confirm", {}, {}, live)).json()).toEqual({ result: "none" });
    expect(await subscriptionOf(who)).toBeNull();
  });

  it("with real payments, a filled list still limits buying to the listed e-mails", async () => {
    const who = await signedInCustomer();
    const live = { ...env, APP_ENV: "production", PAYMENT_MODE: "live" } as Env;
    expect((await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, {}, { ...live, PAYMENT_TEST_EMAILS: "outra@exemplo.com.br" } as Env)).status).toBe(503);
    const listed = await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, {}, { ...live, PAYMENT_TEST_EMAILS: lastEmail, PAYMENT_TEST_PAYER_EMAIL: "test_user_1@testuser.com" } as Env);
    expect(listed.status).toBe(200);
    // Real payments use the customer's own e-mail, never the test buyer.
    expect(provider.requests.at(-1)?.body).toMatchObject({ payer: { email: lastEmail } });
    expect((await call(who, "/v1/account/checkout", { plan: "monthly", devices: 1 }, {}, live)).status).toBe(200);
  });

  it("allows only one active subscription per customer", async () => {
    const who = await signedInCustomer();
    await checkout(who, "monthly", 1);
    provider.pay(provider.lastOrderId());
    await call(who, "/v1/account/checkout/confirm", {});
    const row = await env.DB.prepare("SELECT customer_id AS id FROM subscriptions WHERE provider_reference = ?1").bind(provider.lastOrderId()).first<{ id: string }>();
    await expect(env.DB.prepare(
      "INSERT INTO subscriptions (id, customer_id, plan, devices, status, current_period_end, provider, created_at, updated_at) VALUES ('dupla', ?1, 'monthly', 1, 'active', 1, 'mercadopago', 1, 1)"
    ).bind(row!.id).run()).rejects.toThrow();
  });
});
