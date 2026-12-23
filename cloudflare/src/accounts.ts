import type { Env, RateLimiter } from "./env";
import { HttpError, json, readJson } from "./http";
import { sendMail } from "./mailer";
import { confirmCheckout, listPlans, quoteCheckout, startCheckout } from "./payments";
import { hashPassword, MAXIMUM_PASSWORD_LENGTH, MINIMUM_PASSWORD_LENGTH, spendEqualTime, verifyPassword } from "./passwords";

/**
 * Customer accounts and the subscription page (ADR 0008). Answers never reveal whether an e-mail has an account:
 * register and "forgot" answer the same way and do their database work after the answer; sign-in does the same
 * password work for unknown e-mails. The cookie is HttpOnly/Secure/SameSite=Strict, and every change also requires
 * the request to come from this site.
 */
export const SESSION_COOKIE = "__Host-dl_session";
const SESSION_IDLE_SECONDS = 24 * 3600;
const SESSION_MAXIMUM_SECONDS = 7 * 24 * 3600;
const VERIFY_SECONDS = 24 * 3600;
const RESET_SECONDS = 3600;
/** At most one e-mail of each kind per address in this time, so nobody can flood a mailbox through the site. */
const MAIL_INTERVAL_SECONDS = 600;
const FREE_FAILED_LOGINS = 5;
const FIRST_LOCK_SECONDS = 900;
const MAXIMUM_LOCK_SECONDS = 24 * 3600;
const AUDIT_RETENTION_SECONDS = 365 * 24 * 3600;
const EMAIL_PATTERN = /^[^\s@<>()[\]\\,;:"]+@[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+$/;
const TOKEN_PATTERN = /^[0-9a-f]{64}$/;

interface Customer {
  id: string;
  email: string;
  name: string;
  passwordHash: string;
  emailVerifiedAt: number | null;
  status: string;
  failedLogins: number;
  lockedUntil: number | null;
  lastNoticeAt: number | null;
}

interface Context {
  request: Request;
  env: Env;
  context: ExecutionContext;
  address: string;
  origin: string;
}

export async function handleAccount(request: Request, env: Env, context: ExecutionContext, address: string): Promise<Response> {
  const url = new URL(request.url);
  const ctx: Context = { request, env, context, address, origin: url.origin };
  const route = `${request.method} ${url.pathname}`;
  if (route === "GET /v1/account/me") return await me(ctx);
  if (route === "GET /v1/account/plans") return await listPlans(env, request);
  if (route === "GET /v1/account/quote") return await quoteCheckout(env, request);
  if (request.method !== "POST") throw new HttpError(404, "not_found", "Rota não encontrada.");
  // A page on another site cannot send these, even with the user's cookie.
  if (request.headers.get("origin") !== url.origin) throw new HttpError(403, "invalid_origin", "Origem não permitida.");
  await enforce(env.AUTH_LIMIT, limiterKey(address));
  switch (route) {
    case "POST /v1/account/register": return await register(ctx);
    case "POST /v1/account/verify": return await verifyEmail(ctx);
    case "POST /v1/account/login": return await login(ctx);
    case "POST /v1/account/logout": return await logout(ctx);
    case "POST /v1/account/forgot": return await forgot(ctx);
    case "POST /v1/account/reset": return await reset(ctx);
    case "POST /v1/account/checkout": return await startCheckout(env, request, address);
    case "POST /v1/account/checkout/confirm": return await confirmCheckout(env, request, address);
    default: throw new HttpError(404, "not_found", "Rota não encontrada.");
  }
}

/** Daily cron: expired sessions and codes, and account log entries past their one-year retention. */
export async function removeExpiredAccountData(env: Env, now: number): Promise<void> {
  await env.DB.batch([
    env.DB.prepare("DELETE FROM customer_sessions WHERE expires_at < ?1 OR last_seen_at < ?2").bind(now, now - SESSION_IDLE_SECONDS),
    env.DB.prepare("DELETE FROM customer_tokens WHERE expires_at < ?1").bind(now - 7 * 24 * 3600),
    env.DB.prepare("DELETE FROM customer_audit WHERE occurred_at < ?1").bind(now - AUDIT_RETENTION_SECONDS - 3600)
  ]);
}

async function register(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const email = requireEmail(body.email);
  const name = requireName(body.name);
  const password = requirePassword(body.password, email);
  await enforce(ctx.env.AUTH_EMAIL_LIMIT, email);
  // Hashed for every request, used or not: the answer takes the same time either way.
  const passwordHash = await hashPassword(password, requirePepper(ctx.env));
  background(ctx, completeRegistration(ctx, email, name, passwordHash));
  return json({ status: "check_email" }, 202);
}

async function completeRegistration(ctx: Context, email: string, name: string, passwordHash: string): Promise<void> {
  const now = nowSeconds();
  const existing = await findCustomer(ctx.env, email);
  if (!existing) {
    const id = crypto.randomUUID();
    const inserted = await ctx.env.DB.prepare(
      `INSERT INTO customers (id, email, name, password_hash, created_at, password_changed_at)
       VALUES (?1, ?2, ?3, ?4, ?5, ?5) ON CONFLICT (email) DO NOTHING`
    ).bind(id, email, name, passwordHash, now).run();
    if (inserted.meta.changes === 1) {
      await sendVerification(ctx, id, email);
      await audit(ctx, id, "register", "ok");
    }
    return;
  }
  if (existing.emailVerifiedAt === null) {
    const recent = await ctx.env.DB.prepare(
      "SELECT 1 AS found FROM customer_tokens WHERE customer_id = ?1 AND purpose = 'verify_email' AND created_at > ?2"
    ).bind(existing.id, now - MAIL_INTERVAL_SECONDS).first();
    // Nobody has proved this mailbox yet: the latest registration wins. Someone who registered another person's
    // e-mail first cannot keep their password once the owner registers; earlier links stop working.
    await ctx.env.DB.batch([
      ctx.env.DB.prepare("UPDATE customers SET name = ?2, password_hash = ?3, password_changed_at = ?4 WHERE id = ?1 AND email_verified_at IS NULL")
        .bind(existing.id, name, passwordHash, now),
      ctx.env.DB.prepare("UPDATE customer_tokens SET used_at = ?2 WHERE customer_id = ?1 AND purpose = 'verify_email' AND used_at IS NULL")
        .bind(existing.id, now)
    ]);
    // Repeated registrations do not flood the mailbox; "Esqueci a senha" also confirms the address.
    if (!recent) await sendVerification(ctx, existing.id, existing.email);
    await audit(ctx, existing.id, "register_unverified", recent ? "throttled" : "ok");
    return;
  }
  const noticed = await ctx.env.DB.prepare(
    "UPDATE customers SET last_notice_at = ?2 WHERE id = ?1 AND (last_notice_at IS NULL OR last_notice_at < ?3) RETURNING id"
  ).bind(existing.id, now, now - MAIL_INTERVAL_SECONDS).first();
  if (noticed) {
    await sendMail(ctx.env, {
      to: existing.email,
      subject: "Você já tem uma conta no DeskLume",
      text: `Olá.\n\nAlguém tentou criar uma conta no DeskLume com este e-mail, mas ela já existe. Se foi você e esqueceu a senha, use "Esqueci a senha" em:\n\n${ctx.origin}/conta\n\nSe não foi você, ignore este e-mail: nada foi alterado.\n\nDeskLume, da AJP Tech`
    });
  }
  await audit(ctx, existing.id, "register_existing", noticed ? "ok" : "throttled");
}

async function sendVerification(ctx: Context, customerId: string, email: string): Promise<void> {
  const token = await issueToken(ctx.env, customerId, "verify_email", VERIFY_SECONDS);
  if (!token) return;
  // No name in e-mails: it was typed by whoever registered, who may not own this mailbox.
  await sendMail(ctx.env, {
    to: email,
    subject: "Confirme seu e-mail no DeskLume",
    text: `Olá.\n\nPara ativar sua conta no DeskLume, abra o endereço abaixo em até 24 horas:\n\n${ctx.origin}/conta#confirmar=${token}\n\nSe você não pediu esta conta, ignore este e-mail.\n\nDeskLume, da AJP Tech`
  });
}

async function verifyEmail(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const customerId = await useToken(ctx.env, body.token, "verify_email");
  if (!customerId) throw new HttpError(400, "invalid_token", "Endereço de confirmação inválido ou vencido.");
  await ctx.env.DB.prepare("UPDATE customers SET email_verified_at = coalesce(email_verified_at, ?2) WHERE id = ?1")
    .bind(customerId, nowSeconds()).run();
  await audit(ctx, customerId, "verify_email", "ok");
  return json({ status: "verified" });
}

async function login(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const customer = await checkCredentials(ctx, body.email, body.password);
  const now = nowSeconds();
  const token = randomToken();
  await ctx.env.DB.prepare(
    "INSERT INTO customer_sessions (token_hash, customer_id, created_at, last_seen_at, expires_at) VALUES (?1, ?2, ?3, ?3, ?4)"
  ).bind(await sha256(token), customer.id, now, now + SESSION_MAXIMUM_SECONDS).run();
  await audit(ctx, customer.id, "login", "ok");
  return json({ status: "signed_in" }, 200, {
    "set-cookie": `${SESSION_COOKIE}=${token}; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=${SESSION_MAXIMUM_SECONDS}`
  });
}

/** Sign-in from the app (ADR 0010): the same checks, lock and audit as the page. */
export async function verifyAppCredentials(
  request: Request, env: Env, context: ExecutionContext, address: string, email: unknown, password: unknown
): Promise<{ id: string; email: string }> {
  const ctx: Context = { request, env, context, address, origin: new URL(request.url).origin };
  const customer = await checkCredentials(ctx, email, password);
  await audit(ctx, customer.id, "app_login", "ok");
  return { id: customer.id, email: customer.email };
}

/** Sign-in to the panel (ADR 0011): the same checks and lock as the page, before the second step. */
export async function verifyAdminCredentials(
  request: Request, env: Env, context: ExecutionContext, address: string, email: unknown, password: unknown
): Promise<{ id: string; email: string; name: string }> {
  const ctx: Context = { request, env, context, address, origin: new URL(request.url).origin };
  const customer = await checkCredentials(ctx, email, password);
  return { id: customer.id, email: customer.email, name: customer.name };
}

/**
 * E-mail and password, answering the same way whether or not the e-mail has an account. A correct password clears
 * the failure count; wrong ones lock the account for a growing time.
 */
async function checkCredentials(ctx: Context, emailValue: unknown, passwordValue: unknown): Promise<Customer> {
  const email = requireEmail(emailValue);
  const password = typeof passwordValue === "string" && passwordValue.length <= MAXIMUM_PASSWORD_LENGTH ? passwordValue : "";
  await enforce(ctx.env.AUTH_EMAIL_LIMIT, email);
  const pepper = requirePepper(ctx.env);
  const customer = await findCustomer(ctx.env, email);
  if (!customer) {
    await spendEqualTime(password, pepper);
    throw invalidCredentials();
  }
  const correct = await verifyPassword(password, customer.passwordHash, pepper);
  const now = nowSeconds();
  if (customer.lockedUntil !== null && customer.lockedUntil > now) {
    // Checked after the password work, so a locked account answers as fast as any other.
    background(ctx, audit(ctx, customer.id, "login", "locked"));
    throw new HttpError(429, "rate_limited", "Muitas tentativas. Espere um minuto.");
  }
  if (!correct || customer.status !== "active") {
    background(ctx, recordFailure(ctx, customer.id, now));
    throw invalidCredentials();
  }
  if (customer.emailVerifiedAt === null) {
    background(ctx, audit(ctx, customer.id, "login", "unverified"));
    throw new HttpError(403, "email_not_verified", "Confirme o e-mail antes de entrar.");
  }
  if (customer.failedLogins !== 0 || customer.lockedUntil !== null) {
    await ctx.env.DB.prepare("UPDATE customers SET failed_logins = 0, locked_until = NULL WHERE id = ?1").bind(customer.id).run();
  }
  return customer;
}

/** After 5 wrong passwords in a row the account waits 15 minutes, then 30, 60… up to one day. */
async function recordFailure(ctx: Context, customerId: string, now: number): Promise<void> {
  await ctx.env.DB.prepare(
    `UPDATE customers SET failed_logins = failed_logins + 1,
       locked_until = CASE WHEN failed_logins + 1 >= ?3
         THEN ?2 + min(?5, ?4 * (1 << min(failed_logins + 1 - ?3, 10))) ELSE locked_until END
     WHERE id = ?1`
  ).bind(customerId, now, FREE_FAILED_LOGINS, FIRST_LOCK_SECONDS, MAXIMUM_LOCK_SECONDS).run();
  await audit(ctx, customerId, "login", "failed");
}

async function logout(ctx: Context): Promise<Response> {
  const token = readSessionCookie(ctx.request);
  if (token) {
    const hash = await sha256(token);
    const row = await ctx.env.DB.prepare("DELETE FROM customer_sessions WHERE token_hash = ?1 RETURNING customer_id AS customerId")
      .bind(hash).first<{ customerId: string }>();
    if (row) await audit(ctx, row.customerId, "logout", "ok");
  }
  return new Response(null, {
    status: 204,
    headers: { "set-cookie": `${SESSION_COOKIE}=; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=0`, "cache-control": "no-store" }
  });
}

async function me(ctx: Context): Promise<Response> {
  const customer = await currentCustomer(ctx.env, ctx.request);
  if (!customer) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  const subscription = await ctx.env.DB.prepare(
    `SELECT plan, devices, status, current_period_end AS currentPeriodEnd FROM subscriptions
     WHERE customer_id = ?1 ORDER BY (status = 'active') DESC, current_period_end DESC LIMIT 1`
  ).bind(customer.id).first<{ plan: string; devices: number; status: string; currentPeriodEnd: number }>();
  if (subscription && subscription.status === "active" && subscription.currentPeriodEnd < nowSeconds()) subscription.status = "expired";
  // Paid purchases and those waiting for payment (Pix, boleto); started checkouts without an order are left out.
  const { results: invoices } = await ctx.env.DB.prepare(
    `SELECT substr(id, 1, 8) AS number, plan, devices, kind, amount_cents AS amountCents, status,
            created_at AS createdAt, paid_at AS paidAt
     FROM purchases WHERE customer_id = ?1 AND (status = 'paid' OR (status = 'created' AND provider_order_id IS NOT NULL))
     ORDER BY created_at DESC LIMIT 10`
  ).bind(customer.id).all();
  const seats = await ctx.env.DB.prepare("SELECT COUNT(*) AS count FROM customer_devices WHERE customer_id = ?1 AND released_at IS NULL")
    .bind(customer.id).first<{ count: number }>();
  return json({ name: customer.name, email: customer.email, subscription: subscription ?? null, invoices, devicesInUse: seats?.count ?? 0 });
}

async function forgot(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const email = requireEmail(body.email);
  await enforce(ctx.env.AUTH_EMAIL_LIMIT, email);
  background(ctx, sendReset(ctx, email));
  return json({ status: "check_email" }, 202);
}

async function sendReset(ctx: Context, email: string): Promise<void> {
  const customer = await findCustomer(ctx.env, email);
  if (!customer || customer.status !== "active") return;
  const token = await issueToken(ctx.env, customer.id, "reset_password", RESET_SECONDS);
  if (!token) {
    await audit(ctx, customer.id, "forgot_password", "throttled");
    return;
  }
  await sendMail(ctx.env, {
    to: customer.email,
    subject: "Nova senha do DeskLume",
    text: `Olá.\n\nPara escolher uma nova senha, abra o endereço abaixo em até 1 hora:\n\n${ctx.origin}/conta#nova-senha=${token}\n\nSe você não pediu, ignore este e-mail: sua senha continua a mesma.\n\nDeskLume, da AJP Tech`
  });
  await audit(ctx, customer.id, "forgot_password", "ok");
}

async function reset(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const pepper = requirePepper(ctx.env);
  if (typeof body.token !== "string" || !TOKEN_PATTERN.test(body.token)) {
    throw new HttpError(400, "invalid_token", "Endereço de nova senha inválido ou vencido.");
  }
  const owner = await ctx.env.DB.prepare(
    `SELECT c.id AS id, c.email AS email FROM customer_tokens t JOIN customers c ON c.id = t.customer_id
     WHERE t.token_hash = ?1 AND t.purpose = 'reset_password' AND t.used_at IS NULL AND t.expires_at > ?2 AND c.status = 'active'`
  ).bind(await sha256(body.token), nowSeconds()).first<{ id: string; email: string }>();
  if (!owner) throw new HttpError(400, "invalid_token", "Endereço de nova senha inválido ou vencido.");
  const password = requirePassword(body.password, owner.email);
  if (await useToken(ctx.env, body.token, "reset_password") !== owner.id) {
    throw new HttpError(400, "invalid_token", "Endereço de nova senha inválido ou vencido.");
  }
  const now = nowSeconds();
  // A new password ends every open session and any lock; the e-mail is proved by the link itself.
  await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      `UPDATE customers SET password_hash = ?2, password_changed_at = ?3, email_verified_at = coalesce(email_verified_at, ?3),
         failed_logins = 0, locked_until = NULL WHERE id = ?1`
    ).bind(owner.id, await hashPassword(password, pepper), now),
    ctx.env.DB.prepare("DELETE FROM customer_sessions WHERE customer_id = ?1").bind(owner.id),
    // The app's sign-ins too: a lost or handed-over PC loses the account and its seat.
    ctx.env.DB.prepare("DELETE FROM app_sessions WHERE customer_id = ?1").bind(owner.id),
    // And the panel's: whoever had the old password loses the administrator session as well.
    ctx.env.DB.prepare("DELETE FROM admin_sessions WHERE customer_id = ?1").bind(owner.id),
    ctx.env.DB.prepare("UPDATE customer_tokens SET used_at = ?2 WHERE customer_id = ?1 AND used_at IS NULL").bind(owner.id, now)
  ]);
  await audit(ctx, owner.id, "reset_password", "ok");
  background(ctx, sendMail(ctx.env, {
    to: owner.email,
    subject: "Sua senha do DeskLume foi trocada",
    text: `Olá.\n\nA senha da sua conta no DeskLume acabou de ser trocada, e todos os acessos abertos foram encerrados.\n\nSe não foi você, use "Esqueci a senha" agora em ${ctx.origin}/conta e escolha outra.\n\nDeskLume, da AJP Tech`
  }));
  return json({ status: "password_changed" });
}

export async function currentCustomer(env: Env, request: Request): Promise<Customer | null> {
  const token = readSessionCookie(request);
  if (!token) return null;
  const now = nowSeconds();
  const hash = await sha256(token);
  const customer = await env.DB.prepare(
    `SELECT c.id AS id, c.email AS email, c.name AS name, c.password_hash AS passwordHash,
            c.email_verified_at AS emailVerifiedAt, c.status AS status, c.failed_logins AS failedLogins,
            c.locked_until AS lockedUntil, c.last_notice_at AS lastNoticeAt
     FROM customer_sessions s JOIN customers c ON c.id = s.customer_id
     WHERE s.token_hash = ?1 AND s.expires_at > ?2 AND s.last_seen_at > ?3 AND c.status = 'active'`
  ).bind(hash, now, now - SESSION_IDLE_SECONDS).first<Customer>();
  if (customer) {
    await env.DB.prepare("UPDATE customer_sessions SET last_seen_at = ?2 WHERE token_hash = ?1").bind(hash, now).run();
  }
  return customer;
}

function findCustomer(env: Env, email: string): Promise<Customer | null> {
  return env.DB.prepare(
    `SELECT id, email, name, password_hash AS passwordHash, email_verified_at AS emailVerifiedAt, status,
            failed_logins AS failedLogins, locked_until AS lockedUntil, last_notice_at AS lastNoticeAt
     FROM customers WHERE email = ?1`
  ).bind(email).first<Customer>();
}

/** A new code, unless one of the same kind went to this account in the last 10 minutes (then null). */
async function issueToken(env: Env, customerId: string, purpose: string, lifetime: number): Promise<string | null> {
  const token = randomToken();
  const now = nowSeconds();
  const inserted = await env.DB.prepare(
    `INSERT INTO customer_tokens (token_hash, customer_id, purpose, created_at, expires_at)
     SELECT ?1, ?2, ?3, ?4, ?5 WHERE NOT EXISTS (
       SELECT 1 FROM customer_tokens WHERE customer_id = ?2 AND purpose = ?3 AND created_at > ?6 AND used_at IS NULL)`
  ).bind(await sha256(token), customerId, purpose, now, now + lifetime, now - MAIL_INTERVAL_SECONDS).run();
  return inserted.meta.changes === 1 ? token : null;
}

/** Marks the code as used and returns its customer; a code works once. */
async function useToken(env: Env, token: unknown, purpose: string): Promise<string | null> {
  if (typeof token !== "string" || !TOKEN_PATTERN.test(token)) return null;
  const now = nowSeconds();
  const row = await env.DB.prepare(
    `UPDATE customer_tokens SET used_at = ?3 WHERE token_hash = ?1 AND purpose = ?2 AND used_at IS NULL AND expires_at > ?3
     RETURNING customer_id AS customerId`
  ).bind(await sha256(token), purpose, now).first<{ customerId: string }>();
  return row?.customerId ?? null;
}

/** Work done after the answer, so its time does not depend on which branch ran. Failures are logged without content. */
function background(ctx: Context, task: Promise<unknown>): void {
  ctx.context.waitUntil(task.catch((error: unknown) => {
    console.error("account_background_failed", { reason: error instanceof Error ? error.message : "unknown" });
  }));
}

async function audit(ctx: Context, customerId: string | null, action: string, result: string): Promise<void> {
  await recordAudit(ctx.env, ctx.address, customerId, action, result);
}

export async function recordAudit(env: Env, address: string, customerId: string | null, action: string, result: string): Promise<void> {
  await env.DB.prepare(
    "INSERT INTO customer_audit (customer_id, action, result, network, occurred_at) VALUES (?1, ?2, ?3, ?4, ?5)"
  ).bind(customerId, action, result, network(address), nowSeconds()).run();
}

/** Only the network part of the address: enough to spot abuse, less personal data (LGPD). */
/** Rate-limit key: the whole /64 for IPv6, where one connection can use many addresses. */
export function limiterKey(address: string): string {
  if (!address.includes(":")) return address;
  return `${address.split(":").slice(0, 4).join(":")}::/64`;
}

export function network(address: string): string | null {
  if (/^\d{1,3}(\.\d{1,3}){3}$/.test(address)) return `${address.split(".").slice(0, 3).join(".")}.0/24`;
  if (address.includes(":")) {
    const groups = address.split(":");
    return `${groups.slice(0, 3).join(":")}::/48`;
  }
  return null;
}

export async function readBody(request: Request): Promise<Record<string, unknown>> {
  if (!request.headers.get("content-type")?.toLowerCase().startsWith("application/json")) {
    throw new HttpError(415, "unsupported_media_type", "Envie JSON.");
  }
  const body = await readJson(request, 4096);
  if (typeof body !== "object" || body === null || Array.isArray(body)) throw new HttpError(400, "invalid_request", "Pedido inválido.");
  return body as Record<string, unknown>;
}

function requireEmail(value: unknown): string {
  const email = typeof value === "string" ? value.trim().toLowerCase() : "";
  if (email.length > 254 || !EMAIL_PATTERN.test(email)) throw new HttpError(400, "invalid_email", "E-mail inválido.");
  return email;
}

function requireName(value: unknown): string {
  // No control characters (line breaks included): the name goes into e-mails.
  if (typeof value !== "string" || /\p{Cc}/u.test(value)) throw new HttpError(400, "invalid_name", "Nome inválido.");
  const name = value.trim().replace(/\s+/g, " ");
  if (name.length < 1 || name.length > 100) throw new HttpError(400, "invalid_name", "Nome inválido.");
  return name;
}

function requirePassword(value: unknown, email: string): string {
  if (typeof value !== "string" || [...value].length < MINIMUM_PASSWORD_LENGTH || value.length > MAXIMUM_PASSWORD_LENGTH) {
    throw new HttpError(400, "weak_password", `A senha precisa ter de ${MINIMUM_PASSWORD_LENGTH} a ${MAXIMUM_PASSWORD_LENGTH} caracteres.`);
  }
  if (value.trim().toLowerCase() === email) throw new HttpError(400, "weak_password", "A senha não pode ser o e-mail.");
  return value;
}

function requirePepper(env: Env): string {
  if (!env.PASSWORD_PEPPER || env.PASSWORD_PEPPER.length < 32) throw new HttpError(503, "accounts_unavailable", "Contas indisponíveis.");
  return env.PASSWORD_PEPPER;
}

function readSessionCookie(request: Request): string | null {
  for (const part of (request.headers.get("cookie") ?? "").split(";")) {
    const [name, value] = part.trim().split("=", 2);
    if (name === SESSION_COOKIE && value && TOKEN_PATTERN.test(value)) return value;
  }
  return null;
}

function invalidCredentials(): HttpError {
  return new HttpError(401, "invalid_credentials", "E-mail ou senha incorretos.");
}

async function enforce(limiter: RateLimiter, key: string): Promise<void> {
  if (!(await limiter.limit({ key })).success) throw new HttpError(429, "rate_limited", "Muitas tentativas. Espere um minuto.");
}

export function randomToken(): string {
  return [...crypto.getRandomValues(new Uint8Array(32))].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

export async function sha256(text: string): Promise<string> {
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
  return [...digest].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}
