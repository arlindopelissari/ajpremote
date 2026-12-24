import { env } from "cloudflare:workers";
import { createExecutionContext, waitOnExecutionContext } from "cloudflare:test";
import { beforeEach, describe, expect, it } from "vitest";
import worker from "../src/index";
import { ADMIN_COOKIE, totpCode } from "../src/admin";
import { testOutbox } from "../src/mailer";
import { qrMatrix } from "../src/qr";

const origin = "https://remote.example.com";
const password = "senha-forte-123";
let sequence = 0;

async function send(path: string, body?: unknown, headers: Record<string, string> = {}): Promise<Response> {
  sequence++;
  const request = new Request(`${origin}${path}`, {
    method: body === undefined ? "GET" : "POST",
    headers: {
      "cf-connecting-ip": `198.19.${Math.floor(sequence / 250) % 250}.${sequence % 250}`,
      ...(body === undefined ? {} : { "content-type": "application/json", origin }),
      ...headers
    },
    body: body === undefined ? null : JSON.stringify(body)
  });
  const context = createExecutionContext();
  const response = await worker.fetch(request, env, context);
  await waitOnExecutionContext(context);
  return response;
}

async function account(): Promise<{ email: string; id: string }> {
  sequence++;
  const email = `painel${sequence}@exemplo.com.br`;
  expect((await send("/v1/account/register", { name: "Ana", email, password })).status).toBe(202);
  const token = testOutbox.find((mail) => mail.to === email)?.text.match(/#confirmar=([0-9a-f]{64})/)?.[1];
  expect((await send("/v1/account/verify", { token })).status).toBe(200);
  const row = await env.DB.prepare("SELECT id FROM customers WHERE email = ?1").bind(email).first<{ id: string }>();
  return { email, id: row!.id };
}

function decodeBase32(text: string): Uint8Array {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  const bytes: number[] = [];
  let bits = 0;
  let value = 0;
  for (const character of text.replace(/\s/g, "")) {
    value = (value << 5) | alphabet.indexOf(character);
    bits += 5;
    if (bits >= 8) {
      bytes.push((value >>> (bits - 8)) & 255);
      bits -= 8;
    }
  }
  return new Uint8Array(bytes);
}

const step = (offset = 0) => Math.floor(Date.now() / 1000 / 30) + offset;

/** An administrator with the second step set up; returns the secret to make codes. */
async function admin(): Promise<{ email: string; id: string; secret: Uint8Array }> {
  const owner = await account();
  await env.DB.prepare("INSERT INTO admins (customer_id, created_at) VALUES (?1, unixepoch())").bind(owner.id).run();
  const first = await send("/v1/admin/login", { email: owner.email, password, code: "" });
  expect(first.status).toBe(403);
  expect(await first.json()).toMatchObject({ code: "totp_setup_required" });
  const token = testOutbox.filter((mail) => mail.to === owner.email).at(-1)?.text.match(/#configurar=([0-9a-f]{64})/)?.[1];
  expect(token).toBeDefined();
  const started = await send("/v1/admin/totp/start", { token });
  const { secret, uri, qr } = await started.json<{ secret: string; uri: string; qr: string[] }>();
  expect(uri).toContain(`secret=${secret}`);
  // The QR code carries the same address, made by the server.
  expect(qr).toEqual(qrMatrix(uri));
  const bytes = decodeBase32(secret);
  expect((await send("/v1/admin/totp/confirm", { token, code: "000000" === await totpCode(bytes, step()) ? "111111" : "000000" })).status).toBe(401);
  expect((await send("/v1/admin/totp/confirm", { token, code: await totpCode(bytes, step()) })).status).toBe(200);
  // The link works once.
  expect((await send("/v1/admin/totp/start", { token })).status).toBe(400);
  return { ...owner, secret: bytes };
}

async function signIn(who: { email: string; secret: Uint8Array }, offset: number): Promise<string> {
  const response = await send("/v1/admin/login", { email: who.email, password, code: await totpCode(who.secret, step(offset)) });
  expect(response.status).toBe(200);
  const cookie = response.headers.get("set-cookie") ?? "";
  expect(cookie).toContain("HttpOnly");
  expect(cookie).toContain("SameSite=Strict");
  return cookie.split(";")[0]!;
}

describe("admin panel", () => {
  beforeEach(() => {
    testOutbox.length = 0;
  });

  it("needs the password and a code that is used only once", async () => {
    const owner = await admin();
    expect((await send("/v1/admin/me")).status).toBe(401);
    expect((await send("/v1/admin/login", { email: owner.email, password, code: "" })).status).toBe(401);
    // After an earlier lock that ended, a right code starts the count of locks over.
    await env.DB.prepare("UPDATE admins SET code_locks = 2, locked_until = unixepoch() - 1 WHERE customer_id = ?1").bind(owner.id).run();
    const cookie = await signIn(owner, 1);
    const locks = await env.DB.prepare("SELECT code_locks AS locks FROM admins WHERE customer_id = ?1").bind(owner.id).first<{ locks: number }>();
    expect(locks!.locks).toBe(0);
    expect(await (await send("/v1/admin/me", undefined, { cookie })).json()).toMatchObject({ email: owner.email });
    // The same code again is refused (an earlier step too: the last step used only goes forward).
    expect((await send("/v1/admin/login", { email: owner.email, password, code: await totpCode(owner.secret, step(1)) })).status).toBe(401);
    expect((await send("/v1/admin/logout", {}, { cookie })).status).toBe(200);
    expect((await send("/v1/admin/me", undefined, { cookie })).status).toBe(401);
  });

  it("keeps the setup link while it is valid", async () => {
    const owner = await account();
    await env.DB.prepare("INSERT INTO admins (customer_id, created_at) VALUES (?1, unixepoch())").bind(owner.id).run();
    expect((await send("/v1/admin/login", { email: owner.email, password, code: "" })).status).toBe(403);
    const before = await env.DB.prepare("SELECT setup_token_hash AS hash FROM admins WHERE customer_id = ?1").bind(owner.id).first<{ hash: string }>();
    expect((await send("/v1/admin/login", { email: owner.email, password, code: "" })).status).toBe(403);
    const after = await env.DB.prepare("SELECT setup_token_hash AS hash FROM admins WHERE customer_id = ?1").bind(owner.id).first<{ hash: string }>();
    expect(after!.hash).toBe(before!.hash);
    expect(testOutbox.filter((mail) => mail.to === owner.email && mail.text.includes("#configurar=")).length).toBe(1);
  });

  it("answers someone who is not an administrator like a wrong password", async () => {
    const customer = await account();
    const response = await send("/v1/admin/login", { email: customer.email, password, code: "123456" });
    expect(response.status).toBe(401);
    expect(await response.json()).toMatchObject({ code: "invalid_credentials" });
  });

  it("locks the second step after five wrong codes, longer each time, and warns the owner", async () => {
    const owner = await admin();
    const lockState = () => env.DB.prepare("SELECT locked_until AS lockedUntil, code_locks AS locks FROM admins WHERE customer_id = ?1")
      .bind(owner.id).first<{ lockedUntil: number; locks: number }>();
    const now = () => Math.floor(Date.now() / 1000);
    // Four wrong codes already (the e-mail limit spaces them out in real use).
    await env.DB.prepare("UPDATE admins SET failed_codes = 4 WHERE customer_id = ?1").bind(owner.id).run();
    expect((await send("/v1/admin/login", { email: owner.email, password, code: "000001" })).status).toBe(401);
    let state = await lockState();
    expect(state!.locks).toBe(1);
    expect(state!.lockedUntil).toBeGreaterThan(now() + 800);
    expect(testOutbox.some((mail) => mail.to === owner.email && mail.subject.includes("bloqueado"))).toBe(true);
    const locked = await send("/v1/admin/login", { email: owner.email, password, code: await totpCode(owner.secret, step(1)) });
    expect(locked.status).toBe(429);
    const recorded = await env.DB.prepare("SELECT COUNT(*) AS total FROM admin_audit WHERE admin_id = ?1 AND after_value = '\"locked\"'")
      .bind(owner.id).first<{ total: number }>();
    expect(recorded!.total).toBe(1);

    // The lock ended; five more wrong codes lock it for twice as long.
    await env.DB.prepare("UPDATE admins SET failed_codes = 4, locked_until = ?2 WHERE customer_id = ?1").bind(owner.id, now() - 1).run();
    expect((await send("/v1/admin/login", { email: owner.email, password, code: "000001" })).status).toBe(401);
    state = await lockState();
    expect(state!.locks).toBe(2);
    expect(state!.lockedUntil).toBeGreaterThan(now() + 1_700);
  });

  it("ends the panel session when the password is reset", async () => {
    const owner = await admin();
    const cookie = await signIn(owner, 1);
    expect((await send("/v1/account/forgot", { email: owner.email })).status).toBe(202);
    const token = testOutbox.filter((mail) => mail.to === owner.email).at(-1)?.text.match(/#nova-senha=([0-9a-f]{64})/)?.[1];
    expect(token).toBeDefined();
    expect((await send("/v1/account/reset", { token, password: "outra-senha-forte-456" })).status).toBe(200);
    expect((await send("/v1/admin/me", undefined, { cookie })).status).toBe(401);
  });

  it("refuses changes from another site", async () => {
    const owner = await admin();
    const cookie = await signIn(owner, 1);
    const response = await send("/v1/admin/plans", { monthly: 100, annual: 100 }, { cookie, origin: "https://evil.example" });
    expect(response.status).toBe(403);
  });

  it("grants a subscription, disables an account and records everything", async () => {
    const owner = await admin();
    const cookie = await signIn(owner, 1);
    const customer = await account();
    const end = Math.floor(Date.now() / 1000) + 400 * 86_400;
    const saved = await send("/v1/admin/customer/subscription", { customerId: customer.id, plan: "annual", devices: 3, periodEnd: end }, { cookie });
    expect(saved.status).toBe(200);
    const detail = await (await send(`/v1/admin/customer?id=${customer.id}`, undefined, { cookie })).json<{ subscription: { devices: number; periodEnd: number } }>();
    expect(detail.subscription).toMatchObject({ devices: 3, periodEnd: end });
    const found = await (await send(`/v1/admin/customers?q=${encodeURIComponent(customer.email)}`, undefined, { cookie })).json<{ customers: { id: string }[] }>();
    expect(found.customers.map((item) => item.id)).toEqual([customer.id]);

    expect((await send("/v1/admin/customer/status", { customerId: owner.id, status: "disabled" }, { cookie })).status).toBe(400);
    // Nor another administrator's account.
    const other = await account();
    await env.DB.prepare("INSERT INTO admins (customer_id, created_at) VALUES (?1, unixepoch())").bind(other.id).run();
    const refused = await send("/v1/admin/customer/status", { customerId: other.id, status: "disabled" }, { cookie });
    expect(refused.status).toBe(400);
    expect(await refused.json()).toMatchObject({ code: "admin_account" });
    expect((await send("/v1/admin/customer/status", { customerId: customer.id, status: "disabled" }, { cookie })).status).toBe(200);
    expect((await send("/v1/account/login", { email: customer.email, password })).status).toBe(401);

    const { entries } = await (await send("/v1/admin/audit", undefined, { cookie })).json<{ entries: { action: string; target: string; afterValue: string | null }[] }>();
    expect(entries.find((entry) => entry.action === "subscription_set" && entry.target === customer.id)?.afterValue).toContain('"devices":3');
    expect(entries.some((entry) => entry.action === "customer_view" && entry.target === customer.id)).toBe(true);
    await expect(env.DB.prepare("DELETE FROM admin_audit").run()).rejects.toThrow();
    await expect(env.DB.prepare("UPDATE admin_audit SET action = 'x'").run()).rejects.toThrow();
  });

  it("releases the seats over a smaller number, and all of them when the subscription ends", async () => {
    const owner = await admin();
    const cookie = await signIn(owner, 1);
    const customer = await account();
    const now = Math.floor(Date.now() / 1000);
    const end = now + 30 * 86_400;
    expect((await send("/v1/admin/customer/subscription", { customerId: customer.id, plan: "monthly", devices: 3, periodEnd: end }, { cookie })).status).toBe(200);
    // A second grant at the same time does not make a second subscription.
    const ids = [0, 1, 2].map((index) => String(710_000_000_000 + sequence * 10 + index));
    for (const [index, id] of ids.entries()) {
      await env.DB.prepare("INSERT INTO customer_devices (customer_id, device_id, bound_at, last_seen_at) VALUES (?1, ?2, ?3, ?4)")
        .bind(customer.id, id, now - 1000, now - 100 * index).run();
    }
    const held = () => env.DB.prepare("SELECT device_id AS deviceId FROM customer_devices WHERE customer_id = ?1 AND released_at IS NULL ORDER BY device_id")
      .bind(customer.id).all<{ deviceId: string }>().then((result) => result.results.map((row) => row.deviceId));
    expect((await send("/v1/admin/customer/subscription", { customerId: customer.id, plan: "monthly", devices: 1, periodEnd: end }, { cookie })).status).toBe(200);
    // The PC seen most recently keeps its seat.
    expect(await held()).toEqual([ids[0]]);
    expect((await send("/v1/admin/customer/subscription", { customerId: customer.id, cancel: true }, { cookie })).status).toBe(200);
    expect(await held()).toEqual([]);
    const total = await env.DB.prepare("SELECT COUNT(*) AS total FROM subscriptions WHERE customer_id = ?1").bind(customer.id).first<{ total: number }>();
    expect(total!.total).toBe(1);
  });

  it("changes prices, the Free rule and the ads the app reads", async () => {
    const owner = await admin();
    const cookie = await signIn(owner, 1);
    expect((await send("/v1/admin/plans", { monthly: 3990, annual: 39900 }, { cookie })).status).toBe(200);
    expect((await send("/v1/admin/plans", { monthly: 0, annual: 39900 }, { cookie })).status).toBe(400);

    const policy = await (await send("/v1/admin/free-policy", { intervalSeconds: 600, pauseSeconds: [15, 30], resetAfterIdleHours: 12 }, { cookie })).json<{ version: number }>();
    expect(await (await send("/v1/free-policy")).json()).toEqual({ version: policy.version, intervalSeconds: 600, pauseSeconds: [15, 30], resetAfterIdleHours: 12 });
    const next = await (await send("/v1/admin/free-policy", { intervalSeconds: 900, pauseSeconds: [20], resetAfterIdleHours: 6 }, { cookie })).json<{ version: number }>();
    expect(next.version).toBe(policy.version + 1);
    expect((await send("/v1/admin/free-policy", { intervalSeconds: 10, pauseSeconds: [15], resetAfterIdleHours: 12 }, { cookie })).status).toBe(400);

    const ad = { title: "Promoção", body: "Plano anual com desconto.", buttonText: "Ver", startsAt: Math.floor(Date.now() / 1000) - 60, priority: 10 };
    expect((await send("/v1/admin/campaign", { ...ad, targetUrl: "https://evil.example/" }, { cookie })).status).toBe(400);
    expect((await send("/v1/admin/campaign", { ...ad, targetUrl: "http://remote.ajptech.com.br/conta" }, { cookie })).status).toBe(400);
    expect((await send("/v1/admin/campaign", { ...ad, targetUrl: "https://remote.ajptech.com.br/conta x" }, { cookie })).status).toBe(400);
    expect((await send("/v1/admin/campaign", { ...ad, targetUrl: "https://remote.ajptech.com.br/conta" }, { cookie, origin }).then((r) => r.status))).toBe(200);
    expect((await send("/v1/admin/campaign", { ...ad, title: "Promo\u202ec", targetUrl: "https://remote.ajptech.com.br/conta" }, { cookie })).status).toBe(400);
    expect((await send("/v1/admin/campaign", { ...ad, title: "Linha\num", targetUrl: "https://remote.ajptech.com.br/conta" }, { cookie })).status).toBe(400);
    const { campaigns } = await (await send("/v1/campaigns")).json<{ campaigns: { title: string }[] }>();
    expect(campaigns[0]?.title).toBe("Promoção");
  });

  it("serves the page under the strict policy", async () => {
    const page = await send("/admin");
    expect(page.status).toBe(200);
    expect(page.headers.get("content-security-policy")).toContain("script-src 'self'");
    expect(page.headers.get("x-robots-tag")).toContain("noindex");
    expect(await page.text()).not.toMatch(/<script>|style=/);
    expect(ADMIN_COOKIE.startsWith("__Host-")).toBe(true);
  });
});
