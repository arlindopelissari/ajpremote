import { env } from "cloudflare:workers";
import { createExecutionContext, waitOnExecutionContext } from "cloudflare:test";
import { beforeEach, describe, expect, it } from "vitest";
import worker from "../src/index";
import { network } from "../src/accounts";
import { testOutbox } from "../src/mailer";

const origin = "https://remote.example.com";
let sequence = 0;

interface Client { address: string; cookie: string | null }

function client(): Client {
  sequence++;
  return { address: `198.51.${Math.floor(sequence / 250)}.${sequence % 250}`, cookie: null };
}

function uniqueEmail(): string {
  sequence++;
  return `pessoa${sequence}@exemplo.com.br`;
}

async function call(who: Client, path: string, body?: unknown, headers: Record<string, string> = {}): Promise<Response> {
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
  const response = await worker.fetch(request, env, context);
  await waitOnExecutionContext(context);
  const setCookie = response.headers.get("set-cookie");
  if (setCookie) {
    const value = setCookie.split(";")[0] ?? "";
    who.cookie = value.endsWith("=") ? null : value;
  }
  return response;
}

function lastTokenFor(email: string, marker: "confirmar" | "nova-senha"): string {
  const mail = [...testOutbox].reverse().find((item) => item.to === email && item.text.includes(`#${marker}=`));
  const match = mail?.text.match(new RegExp(`#${marker}=([0-9a-f]{64})`));
  if (!match?.[1]) throw new Error(`sem e-mail ${marker} para ${email}`);
  return match[1];
}

async function createVerifiedAccount(email: string, password = "senha-forte-123"): Promise<Client> {
  const who = client();
  expect((await call(who, "/v1/account/register", { name: "Maria Silva", email, password })).status).toBe(202);
  expect((await call(who, "/v1/account/verify", { token: lastTokenFor(email, "confirmar") })).status).toBe(200);
  return who;
}

describe("customer accounts", () => {
  beforeEach(() => {
    testOutbox.length = 0;
  });

  it("registers, confirms the e-mail, signs in, shows the subscription and signs out", async () => {
    const email = uniqueEmail();
    const who = client();
    expect((await call(who, "/v1/account/register", { name: "Maria Silva", email, password: "senha-forte-123" })).status).toBe(202);
    expect(testOutbox).toHaveLength(1);
    expect(testOutbox[0]?.subject).toBe("Confirme seu e-mail no DeskLume");

    const early = await call(who, "/v1/account/login", { email, password: "senha-forte-123" });
    expect(early.status).toBe(403);
    expect(await early.json()).toMatchObject({ code: "email_not_verified" });

    expect((await call(who, "/v1/account/verify", { token: lastTokenFor(email, "confirmar") })).status).toBe(200);
    const signedIn = await call(who, "/v1/account/login", { email: email.toUpperCase(), password: "senha-forte-123" });
    expect(signedIn.status).toBe(200);
    const cookie = signedIn.headers.get("set-cookie") ?? "";
    expect(cookie).toMatch(/^__Host-dl_session=[0-9a-f]{64}; Path=\/; Secure; HttpOnly; SameSite=Strict; Max-Age=\d+$/);

    const free = await call(who, "/v1/account/me");
    expect(await free.json()).toEqual({ name: "Maria Silva", email, subscription: null, invoices: [], devicesInUse: 0 });

    const customer = await env.DB.prepare("SELECT id FROM customers WHERE email = ?1").bind(email).first<{ id: string }>();
    await env.DB.prepare(
      `INSERT INTO subscriptions (id, customer_id, plan, devices, status, current_period_end, provider, created_at, updated_at)
       VALUES (?1, ?2, 'annual', 3, 'active', 1830000000, 'mercadopago', 1, 1)`
    ).bind(crypto.randomUUID(), customer?.id).run();
    const paid = await call(who, "/v1/account/me");
    expect(await paid.json()).toMatchObject({ subscription: { plan: "annual", devices: 3, status: "active", currentPeriodEnd: 1830000000 } });

    expect((await call(who, "/v1/account/logout", {})).status).toBe(204);
    expect(who.cookie).toBeNull();
    const stolen = { ...client(), cookie: cookie.split(";")[0] ?? null };
    expect((await call(stolen, "/v1/account/me")).status).toBe(401);
  });

  it("stores only hashes of passwords and codes", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email, "segredo-unico-987");
    const row = await env.DB.prepare("SELECT password_hash AS hash FROM customers WHERE email = ?1").bind(email).first<{ hash: string }>();
    expect(row?.hash).toMatch(/^pbkdf2-sha256\$p1\$100000\$/);
    expect(row?.hash).not.toContain("segredo-unico-987");
    const tokens = await env.DB.prepare("SELECT token_hash AS hash FROM customer_tokens").all<{ hash: string }>();
    expect(tokens.results.map((token) => token.hash)).not.toContain(lastTokenFor(email, "confirmar"));
  });

  it("does not reveal whether an e-mail has an account", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email);

    const wrongPassword = await call(client(), "/v1/account/login", { email, password: "outra-senha-qualquer" });
    const unknownEmail = await call(client(), "/v1/account/login", { email: uniqueEmail(), password: "outra-senha-qualquer" });
    expect(wrongPassword.status).toBe(401);
    expect(unknownEmail.status).toBe(401);
    expect((await wrongPassword.json() as { code: string }).code).toBe((await unknownEmail.json() as { code: string }).code);

    testOutbox.length = 0;
    const again = await call(client(), "/v1/account/register", { name: "Outra Pessoa", email, password: "tentativa-de-troca" });
    const fresh = await call(client(), "/v1/account/register", { name: "Outra Pessoa", email: uniqueEmail(), password: "tentativa-de-troca" });
    expect(again.status).toBe(fresh.status);
    expect(await again.json()).toEqual(await fresh.json());
    // The owner is told by e-mail; the account keeps its name and password.
    expect(testOutbox.find((mail) => mail.to === email)?.subject).toBe("Você já tem uma conta no DeskLume");
    expect((await call(client(), "/v1/account/login", { email, password: "senha-forte-123" })).status).toBe(200);

    const forgotKnown = await call(client(), "/v1/account/forgot", { email });
    const forgotUnknown = await call(client(), "/v1/account/forgot", { email: uniqueEmail() });
    expect(forgotKnown.status).toBe(forgotUnknown.status);
    expect(await forgotKnown.json()).toEqual(await forgotUnknown.json());
  });

  it("resets the password once, ends open sessions and refuses the old password", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email);
    const browser = client();
    expect((await call(browser, "/v1/account/login", { email, password: "senha-forte-123" })).status).toBe(200);

    expect((await call(client(), "/v1/account/forgot", { email })).status).toBe(202);
    const token = lastTokenFor(email, "nova-senha");
    expect((await call(client(), "/v1/account/reset", { token, password: "curta" })).status).toBe(400);
    expect((await call(client(), "/v1/account/reset", { token, password: "nova-senha-boa-456" })).status).toBe(200);
    expect((await call(client(), "/v1/account/reset", { token, password: "outra-nova-senha-789" })).status).toBe(400);

    expect((await call(browser, "/v1/account/me")).status).toBe(401);
    expect((await call(client(), "/v1/account/login", { email, password: "senha-forte-123" })).status).toBe(401);
    expect((await call(client(), "/v1/account/login", { email, password: "nova-senha-boa-456" })).status).toBe(200);
    expect(testOutbox.some((mail) => mail.to === email && mail.subject === "Sua senha do DeskLume foi trocada")).toBe(true);
  });

  it("refuses requests from other sites and weak or malformed input", async () => {
    const email = uniqueEmail();
    const blocked = await call(client(), "/v1/account/login", { email, password: "qualquer-senha-1" }, { origin: "https://golpe.example" });
    expect(blocked.status).toBe(403);
    const noOrigin = await call(client(), "/v1/account/register", { name: "A", email, password: "senha-forte-123" }, { origin: "" });
    expect(noOrigin.status).toBe(403);

    expect((await call(client(), "/v1/account/register", { name: "A", email, password: "123456789" })).status).toBe(400);
    expect((await call(client(), "/v1/account/register", { name: "A", email, password: email })).status).toBe(400);
    expect((await call(client(), "/v1/account/register", { name: "A", email: "sem-arroba", password: "senha-forte-123" })).status).toBe(400);
    expect((await call(client(), "/v1/account/register", { name: "A\r\nBcc: x@y.z", email, password: "senha-forte-123" })).status).toBe(400);
    expect((await call(client(), "/v1/account/register", { name: "A", email: "a@b.com>\r\nRCPT", password: "senha-forte-123" })).status).toBe(400);
    expect((await call(client(), "/v1/account/verify", { token: "0".repeat(64) })).status).toBe(400);
  });

  it("limits attempts per e-mail, from any address", async () => {
    const email = uniqueEmail();
    const statuses: number[] = [];
    for (let attempt = 0; attempt < 7; attempt++) {
      statuses.push((await call(client(), "/v1/account/login", { email, password: "tentativa-errada" })).status);
    }
    expect(statuses).toContain(429);
  });

  it("keeps the account log append-only and records only the network", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email);
    await expect(env.DB.prepare("UPDATE customer_audit SET result = 'x'").run()).rejects.toThrow();
    await expect(env.DB.prepare("DELETE FROM customer_audit").run()).rejects.toThrow();
    expect(network("203.0.113.77")).toBe("203.0.113.0/24");
    expect(network("2001:db8:1234:5678::1")).toBe("2001:db8:1234::/48");
  });

  it("does not let someone who registered another person's e-mail first keep the account", async () => {
    const email = uniqueEmail();
    expect((await call(client(), "/v1/account/register", { name: "Invasor", email, password: "senha-do-invasor-1" })).status).toBe(202);
    const attackerLink = lastTokenFor(email, "confirmar");
    // The owner registers later; within 10 minutes no second e-mail goes out, and the first link stops working.
    expect((await call(client(), "/v1/account/register", { name: "Dona", email, password: "senha-da-dona-12" })).status).toBe(202);
    expect((await call(client(), "/v1/account/verify", { token: attackerLink })).status).toBe(400);
    // "Esqueci a senha" confirms the address and lets the owner in with her own password.
    expect((await call(client(), "/v1/account/forgot", { email })).status).toBe(202);
    expect((await call(client(), "/v1/account/reset", { token: lastTokenFor(email, "nova-senha"), password: "senha-da-dona-12" })).status).toBe(200);
    expect((await call(client(), "/v1/account/login", { email, password: "senha-do-invasor-1" })).status).toBe(401);
    const owner = client();
    expect((await call(owner, "/v1/account/login", { email, password: "senha-da-dona-12" })).status).toBe(200);
    expect(await (await call(owner, "/v1/account/me")).json()).toMatchObject({ name: "Dona" });
    expect(testOutbox.every((mail) => !mail.text.includes("Invasor"))).toBe(true);
  });

  it("locks an account after five wrong passwords, even with the right one", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email);
    const customer = await env.DB.prepare("SELECT id FROM customers WHERE email = ?1").bind(email).first<{ id: string }>();
    // Five failures, spread over minutes so the per-minute limit does not interfere.
    await env.DB.prepare("UPDATE customers SET failed_logins = 4 WHERE id = ?1").bind(customer?.id).run();
    expect((await call(client(), "/v1/account/login", { email, password: "errada-de-novo-1" })).status).toBe(401);
    const locked = await env.DB.prepare("SELECT locked_until AS until FROM customers WHERE id = ?1").bind(customer?.id).first<{ until: number }>();
    expect(locked?.until).toBeGreaterThan(Date.now() / 1000 + 800);
    expect((await call(client(), "/v1/account/login", { email, password: "senha-forte-123" })).status).toBe(429);
  });

  it("sends at most one e-mail of each kind per address every 10 minutes", async () => {
    const email = uniqueEmail();
    await createVerifiedAccount(email);
    testOutbox.length = 0;
    // Two of each: with the registration, that is the 5 requests per minute allowed for one e-mail.
    for (let attempt = 0; attempt < 2; attempt++) {
      expect((await call(client(), "/v1/account/forgot", { email })).status).toBe(202);
      expect((await call(client(), "/v1/account/register", { name: "X", email, password: "outra-senha-qualquer" })).status).toBe(202);
    }
    expect(testOutbox.filter((mail) => mail.subject === "Nova senha do DeskLume")).toHaveLength(1);
    expect(testOutbox.filter((mail) => mail.subject === "Você já tem uma conta no DeskLume")).toHaveLength(1);
  });

  it("serves the page with a strict content policy", async () => {
    const page = await call(client(), "/conta");
    expect(page.status).toBe(200);
    expect(page.headers.get("content-type")).toContain("text/html");
    expect(page.headers.get("content-security-policy")).toContain("script-src 'self'");
    expect(page.headers.get("x-frame-options")).toBe("DENY");
    expect(await page.text()).toContain("Minha conta");
    const script = await call(client(), "/conta/app.js");
    const code = await script.text();
    expect(code).not.toContain("innerHTML");
    expect(code).not.toContain("insertAdjacentHTML");
    expect((await call(client(), "/conta/app.css")).headers.get("content-type")).toContain("text/css");
  });
});
