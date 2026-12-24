import { limiterKey, network, randomToken, readBody, sha256, verifyAdminCredentials } from "./accounts";
import type { Env, RateLimiter } from "./env";
import { HttpError, json } from "./http";
import { DEFAULT_FREE_POLICY, readFreePolicy, type FreePolicy } from "./licenses";
import { sendMail } from "./mailer";
import { qrMatrix } from "./qr";

/**
 * Administrative panel API (ADR 0011).
 *
 * - An administrator is a customer account listed in `admins`, added only by a command run by the company.
 * - Signing in always needs the password and a TOTP code; the second step is set up through a one-time e-mailed link.
 * - Sessions are short (30 minutes idle, 8 hours at most) and live in their own cookie.
 * - Every change is written to `admin_audit`, append-only, with the values before and after.
 */
export const ADMIN_COOKIE = "__Host-dl_admin";
const SESSION_IDLE_SECONDS = 30 * 60;
const SESSION_MAXIMUM_SECONDS = 8 * 3_600;
const SETUP_SECONDS = 3_600;
const FREE_FAILED_CODES = 5;
const CODE_LOCK_SECONDS = 15 * 60;
const CODE_LOCK_MAXIMUM_SECONDS = 86_400;
const LAST_SEEN_WRITE_SECONDS = 60;
const TOTP_STEP_SECONDS = 30;
const TOKEN_PATTERN = /^[0-9a-f]{64}$/;
const DEVICE_ID_PATTERN = /^[1-9][0-9]{11}$/;
const MAXIMUM_DEVICES = 50;

interface Admin {
  id: string;
  email: string;
  name: string;
}

interface Context {
  request: Request;
  env: Env;
  context: ExecutionContext;
  address: string;
  origin: string;
}

export async function handleAdmin(request: Request, env: Env, context: ExecutionContext, address: string): Promise<Response> {
  const url = new URL(request.url);
  const ctx: Context = { request, env, context, address, origin: url.origin };
  const route = `${request.method} ${url.pathname}`;
  if (request.method === "GET") {
    await enforce(env.CONNECT_LIMIT, limiterKey(address));
    const admin = await requireAdmin(env, request);
    switch (route) {
      case "GET /v1/admin/me": return json({ email: admin.email, name: admin.name });
      case "GET /v1/admin/overview": return json(await overview(env));
      case "GET /v1/admin/customers": return json({ customers: await searchCustomers(env, url.searchParams.get("q") ?? "") });
      case "GET /v1/admin/customer": {
        const detail = await customerDetail(env, url.searchParams.get("id") ?? "");
        // Looking at a customer's data is recorded too.
        await audit(ctx, admin.id, "customer_view", String((detail.customer as { id: string }).id), null, null);
        return json(detail);
      }
      case "GET /v1/admin/settings": return json(await readSettings(env));
      case "GET /v1/admin/audit": return json({ entries: await readAudit(env) });
      default: throw new HttpError(404, "not_found", "Rota não encontrada.");
    }
  }
  if (request.method !== "POST") throw new HttpError(404, "not_found", "Rota não encontrada.");
  // A page on another site cannot send these, even with the administrator's cookie.
  if (request.headers.get("origin") !== url.origin) throw new HttpError(403, "invalid_origin", "Origem não permitida.");
  await enforce(env.AUTH_LIMIT, limiterKey(address));
  switch (route) {
    case "POST /v1/admin/login": return await login(ctx);
    case "POST /v1/admin/totp/start": return await startTotp(ctx);
    case "POST /v1/admin/totp/confirm": return await confirmTotp(ctx);
    case "POST /v1/admin/logout": return await logout(ctx);
  }
  const admin = await requireAdmin(env, request);
  const body = await readBody(request);
  switch (route) {
    case "POST /v1/admin/customer/subscription": return json(await setSubscription(ctx, admin, body));
    case "POST /v1/admin/customer/status": return json(await setCustomerStatus(ctx, admin, body));
    case "POST /v1/admin/customer/release-device": return json(await releaseDevice(ctx, admin, body));
    case "POST /v1/admin/plans": return json(await setPrices(ctx, admin, body));
    case "POST /v1/admin/free-policy": return json(await setFreePolicy(ctx, admin, body));
    case "POST /v1/admin/campaign": return json(await saveCampaign(ctx, admin, body));
    default: throw new HttpError(404, "not_found", "Rota não encontrada.");
  }
}

/** Daily cron: panel sessions past their end. */
export async function removeExpiredAdminSessions(env: Env, now: number): Promise<void> {
  await env.DB.prepare("DELETE FROM admin_sessions WHERE expires_at < ?1 OR last_seen_at < ?2").bind(now, now - SESSION_IDLE_SECONDS).run();
}

// ---------------------------------------------------------------- sign-in

async function login(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const customer = await verifyAdminCredentials(ctx.request, ctx.env, ctx.context, ctx.address, body.email, body.password);
  const row = await ctx.env.DB.prepare(
    `SELECT totp_secret AS secret, totp_last_step AS lastStep, locked_until AS lockedUntil, setup_expires_at AS setupExpiresAt
     FROM admins WHERE customer_id = ?1`
  ).bind(customer.id).first<{ secret: string | null; lastStep: number; lockedUntil: number | null; setupExpiresAt: number | null }>();
  // Someone who is not an administrator gets the same answer as a wrong password.
  if (!row) {
    await audit(ctx, null, "login", customer.id, null, "not_admin");
    throw new HttpError(401, "invalid_credentials", "E-mail ou senha incorretos.");
  }
  const now = nowSeconds();
  if (!row.secret) {
    // First sign-in: the second step is set up through a link sent to the account's e-mail. While a link is valid no
    // other is made, so a new sign-in with the password cannot spoil a setup in progress; a new link goes only after
    // the last one expired. The condition is in the statement itself, so two sign-ins at once send a single e-mail.
    const token = randomToken();
    const issued = await ctx.env.DB.prepare(
      `UPDATE admins SET setup_token_hash = ?2, setup_expires_at = ?3, setup_sent_at = ?4
       WHERE customer_id = ?1 AND totp_secret IS NULL AND (setup_expires_at IS NULL OR setup_expires_at <= ?4)`
    ).bind(customer.id, await sha256(token), now + SETUP_SECONDS, now).run();
    if (issued.meta.changes === 1) {
      await sendMail(ctx.env, {
        to: customer.email,
        subject: "Configure a verificação em duas etapas do painel Deskfly",
        text: `Olá, ${customer.name}.\n\nPara entrar no painel administrativo do Deskfly, configure a verificação em duas etapas neste endereço, válido por 1 hora:\n\n${ctx.origin}/admin#configurar=${token}\n\nSe não foi você, troque a senha da sua conta agora em ${ctx.origin}/conta.\n\nDeskfly, da AJP Tech`
      });
    }
    await audit(ctx, customer.id, "login", customer.id, null, issued.meta.changes === 1 ? "totp_setup_sent" : "totp_setup_pending");
    throw new HttpError(403, "totp_setup_required", "Enviamos para o seu e-mail um endereço para configurar a verificação em duas etapas.");
  }
  if (row.lockedUntil !== null && row.lockedUntil > now) {
    await audit(ctx, customer.id, "login", customer.id, null, "locked");
    throw new HttpError(429, "rate_limited", "Muitas tentativas. Espere alguns minutos.");
  }
  const step = await verifyTotp(await decryptSecret(ctx, customer.id, row.secret), body.code, now, row.lastStep);
  if (step === null) {
    // Counted in one statement, so codes tried at the same time cannot slip past the count. Every lock in a row lasts
    // twice the last one, up to one day; a correct code starts over.
    const counted = await ctx.env.DB.prepare(
      `UPDATE admins SET
         failed_codes = CASE WHEN failed_codes + 1 >= ?3 THEN 0 ELSE failed_codes + 1 END,
         code_locks = CASE WHEN failed_codes + 1 >= ?3 THEN code_locks + 1 ELSE code_locks END,
         locked_until = CASE WHEN failed_codes + 1 >= ?3 THEN ?2 + min(?5, ?4 * (1 << min(code_locks, 7))) ELSE locked_until END
       WHERE customer_id = ?1
       RETURNING failed_codes AS failedCodes, locked_until AS lockedUntil`
    ).bind(customer.id, now, FREE_FAILED_CODES, CODE_LOCK_SECONDS, CODE_LOCK_MAXIMUM_SECONDS)
      .first<{ failedCodes: number; lockedUntil: number | null }>();
    const lockedNow = counted !== null && counted.failedCodes === 0 && counted.lockedUntil !== null && counted.lockedUntil > now;
    await audit(ctx, customer.id, "login", customer.id, null, lockedNow ? "wrong_code_locked" : "wrong_code");
    if (lockedNow) {
      // The password is right but the codes are not: the owner should know someone may have the password.
      ctx.context.waitUntil(sendMail(ctx.env, {
        to: customer.email,
        subject: "Painel Deskfly bloqueado por códigos incorretos",
        text: `Olá, ${customer.name}.\n\nO acesso ao painel administrativo do Deskfly foi bloqueado depois de vários códigos de verificação incorretos, informados com a senha correta da sua conta.\n\nSe não foi você, troque a senha agora em ${ctx.origin}/conta.\n\nDeskfly, da AJP Tech`
      }).catch(() => undefined));
    }
    throw new HttpError(401, "invalid_code", "Código de verificação incorreto.");
  }
  // The step is taken only if no other sign-in used it first and the account is not locked, so one code opens one
  // session.
  const taken = await ctx.env.DB.prepare(
    `UPDATE admins SET totp_last_step = ?2, failed_codes = 0, code_locks = 0, locked_until = NULL
     WHERE customer_id = ?1 AND totp_last_step < ?2 AND (locked_until IS NULL OR locked_until <= ?3)`
  ).bind(customer.id, step, now).run();
  if (taken.meta.changes !== 1) {
    await audit(ctx, customer.id, "login", customer.id, null, "code_reused");
    throw new HttpError(401, "invalid_code", "Código de verificação incorreto.");
  }
  const token = randomToken();
  await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      "INSERT INTO admin_sessions (token_hash, customer_id, created_at, last_seen_at, expires_at) VALUES (?1, ?2, ?3, ?3, ?4)"
    ).bind(await sha256(token), customer.id, now, now + SESSION_MAXIMUM_SECONDS),
    auditStatement(ctx, customer.id, "login", customer.id, null, "ok")
  ]);
  return json({ status: "signed_in" }, 200, {
    "set-cookie": `${ADMIN_COOKIE}=${token}; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=${SESSION_MAXIMUM_SECONDS}`
  });
}

async function logout(ctx: Context): Promise<Response> {
  const token = readCookie(ctx.request);
  if (token) {
    const row = await ctx.env.DB.prepare("DELETE FROM admin_sessions WHERE token_hash = ?1 RETURNING customer_id AS customerId")
      .bind(await sha256(token)).first<{ customerId: string }>();
    if (row) await audit(ctx, row.customerId, "logout", row.customerId, null, null);
  }
  return json({ status: "signed_out" }, 200, { "set-cookie": `${ADMIN_COOKIE}=; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=0` });
}

/** Opens the e-mailed link: a new secret to add to the authenticator app. The link stays valid until confirmed. */
async function startTotp(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const owner = await setupOwner(ctx.env, body.token);
  const secret = crypto.getRandomValues(new Uint8Array(20));
  await ctx.env.DB.batch([
    ctx.env.DB.prepare("UPDATE admins SET pending_secret = ?2 WHERE customer_id = ?1")
      .bind(owner.id, await encryptSecret(ctx.env, owner.id, secret)),
    auditStatement(ctx, owner.id, "totp_start", owner.id, null, null)
  ]);
  const encoded = base32(secret);
  const label = encodeURIComponent(`Deskfly:${owner.email}`);
  const uri = `otpauth://totp/${label}?secret=${encoded}&issuer=Deskfly&algorithm=SHA1&digits=6&period=30`;
  // The QR code is made here, so the key never goes to an outside service; the page only draws its squares.
  return json({ secret: encoded, uri, qr: qrMatrix(uri) });
}

async function confirmTotp(ctx: Context): Promise<Response> {
  const body = await readBody(ctx.request);
  const owner = await setupOwner(ctx.env, body.token);
  const pending = await ctx.env.DB.prepare("SELECT pending_secret AS pending FROM admins WHERE customer_id = ?1")
    .bind(owner.id).first<{ pending: string | null }>();
  if (!pending?.pending) throw new HttpError(400, "invalid_token", "Abra de novo o endereço recebido por e-mail.");
  const step = await verifyTotp(await decryptSecret(ctx, owner.id, pending.pending), body.code, nowSeconds(), 0);
  if (step === null) {
    await audit(ctx, owner.id, "totp_setup", owner.id, null, "wrong_code");
    throw new HttpError(401, "invalid_code", "Código de verificação incorreto. Confira a hora do celular.");
  }
  // Only the secret that was checked is kept: if the link was opened again meanwhile, the code no longer matches.
  const [done] = await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      `UPDATE admins SET totp_secret = pending_secret, totp_last_step = ?3, pending_secret = NULL, setup_token_hash = NULL,
         setup_expires_at = NULL, failed_codes = 0, code_locks = 0, locked_until = NULL
       WHERE customer_id = ?1 AND setup_token_hash = ?2 AND pending_secret = ?4 AND totp_secret IS NULL`
    ).bind(owner.id, await sha256(String(body.token)), step, pending.pending),
    auditStatement(ctx, owner.id, "totp_setup", owner.id, null, "ok", true),
    // Any session from before the new second step ends.
    ctx.env.DB.prepare("DELETE FROM admin_sessions WHERE customer_id = ?1").bind(owner.id)
  ]);
  if (!done || done.meta.changes !== 1) throw new HttpError(400, "invalid_token", "Endereço inválido ou vencido.");
  return json({ status: "ready" });
}

async function setupOwner(env: Env, token: unknown): Promise<{ id: string; email: string }> {
  if (typeof token !== "string" || !TOKEN_PATTERN.test(token)) throw new HttpError(400, "invalid_token", "Endereço inválido ou vencido.");
  const owner = await env.DB.prepare(
    `SELECT a.customer_id AS id, c.email AS email FROM admins a JOIN customers c ON c.id = a.customer_id
     WHERE a.setup_token_hash = ?1 AND a.setup_expires_at > ?2 AND a.totp_secret IS NULL AND c.status = 'active'`
  ).bind(await sha256(token), nowSeconds()).first<{ id: string; email: string }>();
  if (!owner) throw new HttpError(400, "invalid_token", "Endereço inválido ou vencido.");
  return owner;
}

async function requireAdmin(env: Env, request: Request): Promise<Admin> {
  const token = readCookie(request);
  if (!token) throw new HttpError(401, "signed_out", "Entre no painel.");
  const now = nowSeconds();
  const hash = await sha256(token);
  const admin = await env.DB.prepare(
    `SELECT c.id AS id, c.email AS email, c.name AS name, s.last_seen_at AS lastSeenAt FROM admin_sessions s
     JOIN admins a ON a.customer_id = s.customer_id JOIN customers c ON c.id = a.customer_id
     WHERE s.token_hash = ?1 AND s.expires_at > ?2 AND s.last_seen_at > ?3 AND c.status = 'active' AND a.totp_secret IS NOT NULL`
  ).bind(hash, now, now - SESSION_IDLE_SECONDS).first<Admin & { lastSeenAt: number }>();
  if (!admin) throw new HttpError(401, "signed_out", "Entre no painel.");
  // Written at most once a minute: enough for the 30-minute idle limit, without a write on every read.
  if (now - admin.lastSeenAt >= LAST_SEEN_WRITE_SECONDS) {
    await env.DB.prepare("UPDATE admin_sessions SET last_seen_at = ?2 WHERE token_hash = ?1").bind(hash, now).run();
  }
  return { id: admin.id, email: admin.email, name: admin.name };
}

function readCookie(request: Request): string | null {
  for (const part of (request.headers.get("cookie") ?? "").split(";")) {
    const [name, value] = part.trim().split("=", 2);
    if (name === ADMIN_COOKIE && value && TOKEN_PATTERN.test(value)) return value;
  }
  return null;
}

// ---------------------------------------------------------------- reading

async function overview(env: Env): Promise<Record<string, number>> {
  const now = nowSeconds();
  const row = await env.DB.prepare(
    `SELECT
       (SELECT COUNT(*) FROM customers) AS customers,
       (SELECT COUNT(*) FROM customers WHERE email_verified_at IS NOT NULL) AS verifiedCustomers,
       (SELECT COUNT(*) FROM subscriptions WHERE status = 'active' AND current_period_end > ?1) AS activeSubscriptions,
       (SELECT coalesce(SUM(devices), 0) FROM subscriptions WHERE status = 'active' AND current_period_end > ?1) AS seatsSold,
       (SELECT COUNT(*) FROM customer_devices WHERE released_at IS NULL) AS seatsInUse,
       (SELECT coalesce(SUM(amount_cents), 0) FROM purchases WHERE status = 'paid' AND live_mode = 1 AND paid_at > ?2) AS revenue30Cents,
       (SELECT COUNT(*) FROM purchases WHERE status = 'paid' AND live_mode = 1 AND paid_at > ?2) AS sales30,
       (SELECT COUNT(*) FROM devices WHERE last_seen_at > ?3) AS devicesSeen7`
  ).bind(now, now - 30 * 86_400, now - 7 * 86_400).first<Record<string, number>>();
  return row ?? {};
}

async function searchCustomers(env: Env, query: string): Promise<unknown[]> {
  const text = query.trim().slice(0, 100);
  const pattern = `%${text.replace(/[\\%_]/g, (character) => `\\${character}`)}%`;
  const { results } = await env.DB.prepare(
    `SELECT c.id, c.email, c.name, c.status, c.created_at AS createdAt, c.email_verified_at IS NOT NULL AS verified,
            s.plan, s.devices, s.current_period_end AS periodEnd
     FROM customers c LEFT JOIN subscriptions s ON s.customer_id = c.id AND s.status = 'active'
     WHERE ?1 = '' OR c.email LIKE ?2 ESCAPE '\\' OR c.name LIKE ?2 ESCAPE '\\'
     ORDER BY c.created_at DESC LIMIT 50`
  ).bind(text, pattern).all();
  return results;
}

async function customerDetail(env: Env, id: string): Promise<Record<string, unknown>> {
  const customer = await env.DB.prepare(
    `SELECT id, email, name, status, created_at AS createdAt, email_verified_at AS emailVerifiedAt, locked_until AS lockedUntil
     FROM customers WHERE id = ?1`
  ).bind(id).first();
  if (!customer) throw new HttpError(404, "not_found", "Cliente não encontrado.");
  const [subscription, seats, purchases, events] = await Promise.all([
    env.DB.prepare(
      `SELECT plan, devices, status, current_period_end AS periodEnd, provider_reference AS reference
       FROM subscriptions WHERE customer_id = ?1 AND status = 'active'`
    ).bind(id).first(),
    env.DB.prepare(
      `SELECT device_id AS deviceId, bound_at AS boundAt, last_seen_at AS lastSeenAt
       FROM customer_devices WHERE customer_id = ?1 AND released_at IS NULL ORDER BY last_seen_at DESC`
    ).bind(id).all(),
    env.DB.prepare(
      `SELECT substr(id, 1, 8) AS number, plan, devices, amount_cents AS amountCents, status, kind, live_mode AS liveMode,
              created_at AS createdAt, paid_at AS paidAt
       FROM purchases WHERE customer_id = ?1 ORDER BY created_at DESC LIMIT 20`
    ).bind(id).all(),
    env.DB.prepare(
      "SELECT action, result, network, occurred_at AS occurredAt FROM customer_audit WHERE customer_id = ?1 ORDER BY id DESC LIMIT 30"
    ).bind(id).all()
  ]);
  return { customer, subscription, seats: seats.results, purchases: purchases.results, events: events.results };
}

async function readSettings(env: Env): Promise<Record<string, unknown>> {
  const [plans, campaigns] = await Promise.all([
    env.DB.prepare("SELECT id, months, price_cents AS priceCents, updated_at AS updatedAt FROM plans ORDER BY months").all(),
    env.DB.prepare(
      `SELECT id, title, body, button_text AS buttonText, target_url AS targetUrl, starts_at AS startsAt, ends_at AS endsAt,
              priority, active FROM campaigns ORDER BY priority DESC, starts_at DESC LIMIT 50`
    ).all()
  ]);
  return { plans: plans.results, freePolicy: await readFreePolicy(env), campaigns: campaigns.results };
}

async function readAudit(env: Env): Promise<unknown[]> {
  const { results } = await env.DB.prepare(
    `SELECT a.id, c.email AS admin, a.action, a.target, a.before_value AS beforeValue, a.after_value AS afterValue,
            a.network, a.occurred_at AS occurredAt
     FROM admin_audit a LEFT JOIN customers c ON c.id = a.admin_id ORDER BY a.id DESC LIMIT 100`
  ).all();
  return results;
}

// ---------------------------------------------------------------- changes

/** Grants, changes or ends a customer's subscription by hand (courtesy, support). Payments are not touched. */
async function setSubscription(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const customerId = await requireCustomer(ctx.env, body.customerId);
  const before = await ctx.env.DB.prepare(
    "SELECT id, plan, devices, current_period_end AS periodEnd FROM subscriptions WHERE customer_id = ?1 AND status = 'active'"
  ).bind(customerId).first<{ id: string; plan: string; devices: number; periodEnd: number }>();
  const now = nowSeconds();
  let change: D1PreparedStatement;
  let after: Record<string, unknown> | null;
  if (body.cancel === true) {
    if (!before) throw new HttpError(400, "no_subscription", "O cliente não tem assinatura ativa.");
    change = ctx.env.DB.prepare("UPDATE subscriptions SET status = 'canceled', updated_at = ?2 WHERE id = ?1 AND status = 'active'")
      .bind(before.id, now);
    after = null;
  } else {
    const plan = body.plan;
    const devices = body.devices;
    const periodEnd = body.periodEnd;
    if (plan !== "monthly" && plan !== "annual") throw new HttpError(400, "invalid_plan", "Plano inválido.");
    if (typeof devices !== "number" || !Number.isInteger(devices) || devices < 1 || devices > MAXIMUM_DEVICES) {
      throw new HttpError(400, "invalid_devices", `Escolha de 1 a ${MAXIMUM_DEVICES} dispositivos.`);
    }
    if (typeof periodEnd !== "number" || !Number.isInteger(periodEnd) || periodEnd <= now || periodEnd > now + 20 * 366 * 86_400) {
      throw new HttpError(400, "invalid_date", "Escolha uma validade futura, de até 20 anos.");
    }
    after = { plan, devices, periodEnd };
    change = before
      ? ctx.env.DB.prepare(
        `UPDATE subscriptions SET plan = ?2, devices = ?3, current_period_end = ?4, updated_at = ?5,
           provider_reference = coalesce(provider_reference, 'painel') WHERE id = ?1 AND status = 'active'`
      ).bind(before.id, plan, devices, periodEnd, now)
      // Only if the customer still has no active subscription: two clicks at once do not make two.
      : ctx.env.DB.prepare(
        `INSERT INTO subscriptions (id, customer_id, plan, devices, status, current_period_end, provider, provider_reference, created_at, updated_at)
         SELECT ?1, ?2, ?3, ?4, 'active', ?5, 'mercadopago', 'painel', ?6, ?6
         WHERE NOT EXISTS (SELECT 1 FROM subscriptions WHERE customer_id = ?2 AND status = 'active')`
      ).bind(crypto.randomUUID(), customerId, plan, devices, periodEnd, now);
  }
  // In one transaction: the change, its record (only if the change happened) and the seats over the new number,
  // released starting from the PCs seen longest ago. Without an active subscription no seat is kept.
  const [changed] = await ctx.env.DB.batch([
    change,
    auditStatement(ctx, admin.id, after ? "subscription_set" : "subscription_cancel", customerId, before, after, true),
    ctx.env.DB.prepare(
      `UPDATE customer_devices SET released_at = ?2, release_reason = 'device_removed'
       WHERE customer_id = ?1 AND released_at IS NULL AND id NOT IN (
         SELECT id FROM customer_devices WHERE customer_id = ?1 AND released_at IS NULL
         ORDER BY last_seen_at DESC, id DESC
         LIMIT coalesce((SELECT devices FROM subscriptions WHERE customer_id = ?1 AND status = 'active'), 0))`
    ).bind(customerId, now)
  ]);
  if (!changed || changed.meta.changes !== 1) {
    throw new HttpError(409, "conflict", "A assinatura mudou enquanto você editava. Abra o cliente de novo.");
  }
  return { status: after ? "saved" : "canceled" };
}

/** Disabling ends every session of the account, on the page and in the app. Administrators are not changed here. */
async function setCustomerStatus(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const customerId = await requireCustomer(ctx.env, body.customerId);
  const status = body.status;
  if (status !== "active" && status !== "disabled") throw new HttpError(400, "invalid_status", "Situação inválida.");
  const isAdmin = await ctx.env.DB.prepare("SELECT 1 AS found FROM admins WHERE customer_id = ?1").bind(customerId).first();
  if (isAdmin) throw new HttpError(400, "admin_account", "A conta de um administrador não muda pelo painel.");
  const before = await ctx.env.DB.prepare("SELECT status FROM customers WHERE id = ?1").bind(customerId).first<{ status: string }>();
  const statements = [
    ctx.env.DB.prepare("UPDATE customers SET status = ?2 WHERE id = ?1").bind(customerId, status),
    auditStatement(ctx, admin.id, "customer_status", customerId, before, { status })
  ];
  if (status === "disabled") {
    statements.push(
      ctx.env.DB.prepare("DELETE FROM customer_sessions WHERE customer_id = ?1").bind(customerId),
      ctx.env.DB.prepare("DELETE FROM app_sessions WHERE customer_id = ?1").bind(customerId)
    );
  }
  await ctx.env.DB.batch(statements);
  return { status };
}

/** Frees a seat for the customer; it does not count against the customer's monthly limit of changes. */
async function releaseDevice(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const customerId = await requireCustomer(ctx.env, body.customerId);
  const deviceId = body.deviceId;
  if (typeof deviceId !== "string" || !DEVICE_ID_PATTERN.test(deviceId)) throw new HttpError(400, "invalid_device", "PC inválido.");
  const now = nowSeconds();
  const [released] = await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      `UPDATE customer_devices SET released_at = ?3, release_reason = 'device_removed'
       WHERE customer_id = ?1 AND device_id = ?2 AND released_at IS NULL`
    ).bind(customerId, deviceId, now),
    auditStatement(ctx, admin.id, "device_release", customerId, { deviceId }, null, true),
    ctx.env.DB.prepare("DELETE FROM app_sessions WHERE customer_id = ?1 AND device_id = ?2").bind(customerId, deviceId)
  ]);
  if (!released || released.meta.changes === 0) throw new HttpError(404, "not_found", "Esse PC não ocupa vaga desse cliente.");
  return { status: "released" };
}

async function setPrices(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const prices = { monthly: body.monthly, annual: body.annual };
  for (const value of Object.values(prices)) {
    if (typeof value !== "number" || !Number.isInteger(value) || value < 100 || value > 10_000_000) {
      throw new HttpError(400, "invalid_price", "Preço inválido: informe de R$ 1,00 a R$ 100.000,00.");
    }
  }
  const before = await ctx.env.DB.prepare("SELECT id, price_cents AS priceCents FROM plans").all();
  const now = nowSeconds();
  await ctx.env.DB.batch([
    ...Object.entries(prices).map(([id, cents]) =>
      ctx.env.DB.prepare("UPDATE plans SET price_cents = ?2, updated_at = ?3 WHERE id = ?1").bind(id, cents, now)),
    auditStatement(ctx, admin.id, "prices", "plans", before.results, prices)
  ]);
  return { status: "saved" };
}

async function setFreePolicy(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const before = await readFreePolicy(ctx.env);
  const interval = body.intervalSeconds;
  const pauses = body.pauseSeconds;
  const reset = body.resetAfterIdleHours;
  const valid = typeof interval === "number" && Number.isInteger(interval) && interval >= 60 && interval <= 86_400
    && Array.isArray(pauses) && pauses.length >= 1 && pauses.length <= 20
    && pauses.every((item) => typeof item === "number" && Number.isInteger(item) && item >= 1 && item <= 3_600)
    && typeof reset === "number" && Number.isInteger(reset) && reset >= 1 && reset <= 720;
  if (!valid) throw new HttpError(400, "invalid_policy", "Regra inválida: intervalo de 60 s a 1 dia, de 1 a 20 pausas de até 1 hora.");
  const rule = { intervalSeconds: interval, pauseSeconds: pauses as number[], resetAfterIdleHours: reset };
  // The version goes up in the statement itself, so two saves at once still give two versions.
  const [saved] = await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      `INSERT INTO settings (key, value, updated_at)
       VALUES ('free_policy', json_set(?1, '$.version',
         coalesce((SELECT json_extract(value, '$.version') FROM settings WHERE key = 'free_policy'), ?3) + 1), ?2)
       ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
       RETURNING value`
    ).bind(JSON.stringify(rule), nowSeconds(), DEFAULT_FREE_POLICY.version),
    auditStatement(ctx, admin.id, "free_policy", "free_policy", before, rule)
  ]);
  const value = (saved?.results?.[0] as { value?: string } | undefined)?.value;
  return value ? JSON.parse(value) as FreePolicy : await readFreePolicy(ctx.env);
}

/** Creates or changes an ad. The same limits as the app checks: text only, button to an https address of the site. */
async function saveCampaign(ctx: Context, admin: Admin, body: Record<string, unknown>): Promise<unknown> {
  const id = body.id === undefined || body.id === "" ? crypto.randomUUID() : body.id;
  if (typeof id !== "string" || !/^[a-z0-9-]{1,100}$/.test(id)) throw new HttpError(400, "invalid_campaign", "Identificador inválido.");
  const title = plainText(body.title, 1, 80, "Título", true);
  const text = plainText(body.body, 1, 240, "Texto", false);
  const buttonText = body.buttonText === "" || body.buttonText === null || body.buttonText === undefined
    ? null : plainText(body.buttonText, 1, 30, "Botão", true);
  const rawTarget = body.targetUrl === "" || body.targetUrl === null || body.targetUrl === undefined ? null : body.targetUrl;
  if ((buttonText === null) !== (rawTarget === null)) throw new HttpError(400, "invalid_campaign", "Informe o texto do botão e o endereço juntos.");
  const targetUrl = rawTarget === null ? null : allowedTarget(rawTarget);
  if (rawTarget !== null && targetUrl === null) {
    throw new HttpError(400, "invalid_campaign", "O endereço do botão precisa ser https e do site ajptech.com.br.");
  }
  const startsAt = body.startsAt;
  const endsAt = body.endsAt === null || body.endsAt === undefined ? null : body.endsAt;
  if (typeof startsAt !== "number" || !Number.isInteger(startsAt) || (endsAt !== null && (typeof endsAt !== "number" || !Number.isInteger(endsAt) || endsAt <= startsAt))) {
    throw new HttpError(400, "invalid_campaign", "Datas inválidas.");
  }
  const priority = body.priority ?? 0;
  if (typeof priority !== "number" || !Number.isInteger(priority) || priority < -1000 || priority > 1000) {
    throw new HttpError(400, "invalid_campaign", "Prioridade inválida.");
  }
  const active = body.active === false ? 0 : 1;
  const before = await ctx.env.DB.prepare("SELECT title, body, button_text, target_url, starts_at, ends_at, priority, active FROM campaigns WHERE id = ?1")
    .bind(id).first();
  const after = { title, body: text, buttonText, targetUrl, startsAt, endsAt, priority, active };
  await ctx.env.DB.batch([
    ctx.env.DB.prepare(
      `INSERT INTO campaigns (id, title, body, button_text, target_url, starts_at, ends_at, priority, active)
       VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9)
       ON CONFLICT (id) DO UPDATE SET title = excluded.title, body = excluded.body, button_text = excluded.button_text,
         target_url = excluded.target_url, starts_at = excluded.starts_at, ends_at = excluded.ends_at,
         priority = excluded.priority, active = excluded.active`
    ).bind(id, title, text, buttonText, targetUrl, startsAt, endsAt, priority, active),
    auditStatement(ctx, admin.id, "campaign", id, before, after)
  ]);
  return { id };
}

/** The address as it will be stored and opened, or null. Spaces and control characters are refused, not cleaned up. */
function allowedTarget(value: unknown): string | null {
  if (typeof value !== "string" || value.length > 300 || /[\s\u0000-\u001f\u007f]/.test(value)) return null;
  try {
    const url = new URL(value);
    const allowed = url.protocol === "https:" && !url.username && !url.password && url.port === ""
      && (url.hostname === "ajptech.com.br" || url.hostname.endsWith(".ajptech.com.br"));
    return allowed && url.href.length <= 300 ? url.href : null;
  } catch {
    return null;
  }
}

/** Text shown in the app. Characters that reorder text (bidi) are never allowed; one-line fields refuse line breaks. */
function plainText(value: unknown, minimum: number, maximum: number, field: string, singleLine: boolean): string {
  const forbidden = singleLine
    ? /[\u0000-\u001f\u007f\u2028\u2029\u202a-\u202e\u2066-\u2069]/
    : /[\u0000-\u0009\u000b-\u001f\u007f\u2028\u2029\u202a-\u202e\u2066-\u2069]/;
  if (typeof value !== "string" || forbidden.test(value)) throw new HttpError(400, "invalid_campaign", `${field} inválido.`);
  const text = value.trim();
  if (text.length < minimum || text.length > maximum) throw new HttpError(400, "invalid_campaign", `${field}: de ${minimum} a ${maximum} caracteres.`);
  return text;
}

async function requireCustomer(env: Env, value: unknown): Promise<string> {
  if (typeof value !== "string" || value.length > 100) throw new HttpError(400, "invalid_customer", "Cliente inválido.");
  const row = await env.DB.prepare("SELECT id FROM customers WHERE id = ?1").bind(value).first<{ id: string }>();
  if (!row) throw new HttpError(404, "not_found", "Cliente não encontrado.");
  return row.id;
}

/**
 * The record of an action, to run in the same batch (one transaction) as the change it describes. With whenChanged,
 * it is written only if the statement just before it changed a row: a change that did not happen is not recorded.
 */
function auditStatement(
  ctx: Context, adminId: string | null, action: string, target: string | null, before: unknown, after: unknown, whenChanged = false
): D1PreparedStatement {
  return ctx.env.DB.prepare(
    `INSERT INTO admin_audit (admin_id, action, target, before_value, after_value, network, occurred_at)
     SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7 WHERE ?8 = 0 OR changes() > 0`
  ).bind(
    adminId, action, target,
    before === null || before === undefined ? null : JSON.stringify(before),
    after === null || after === undefined ? null : JSON.stringify(after),
    network(ctx.address), nowSeconds(), whenChanged ? 1 : 0
  );
}

async function audit(ctx: Context, adminId: string | null, action: string, target: string | null, before: unknown, after: unknown): Promise<void> {
  await auditStatement(ctx, adminId, action, target, before, after).run();
}

// ---------------------------------------------------------------- TOTP (RFC 6238: SHA-1, 6 digits, 30 seconds)

/** Returns the 30-second step the code belongs to (one step of clock difference either way), or null. */
export async function verifyTotp(secret: Uint8Array, code: unknown, now: number, lastStep: number): Promise<number | null> {
  if (typeof code !== "string" || !/^\d{6}$/.test(code.trim())) return null;
  const typed = code.trim();
  const current = Math.floor(now / TOTP_STEP_SECONDS);
  for (const step of [current - 1, current, current + 1]) {
    if (step > lastStep && await totpCode(secret, step) === typed) return step;
  }
  return null;
}

export async function totpCode(secret: Uint8Array, step: number): Promise<string> {
  const counter = new Uint8Array(8);
  new DataView(counter.buffer).setBigUint64(0, BigInt(step));
  const key = await crypto.subtle.importKey("raw", new Uint8Array(secret), { name: "HMAC", hash: "SHA-1" }, false, ["sign"]);
  const mac = new Uint8Array(await crypto.subtle.sign("HMAC", key, counter));
  const offset = mac[19]! & 0x0f;
  const value = ((mac[offset]! & 0x7f) << 24) | (mac[offset + 1]! << 16) | (mac[offset + 2]! << 8) | mac[offset + 3]!;
  return String(value % 1_000_000).padStart(6, "0");
}

export function base32(bytes: Uint8Array): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = 0;
  let value = 0;
  let output = "";
  for (const byte of bytes) {
    value = (value << 8) | byte;
    bits += 8;
    while (bits >= 5) {
      output += alphabet[(value >>> (bits - 5)) & 31];
      bits -= 5;
    }
  }
  if (bits > 0) output += alphabet[(value << (5 - bits)) & 31];
  return output;
}

/** The secret is encrypted with a key derived from PASSWORD_PEPPER: a copy of the database alone does not reveal it. */
async function secretKey(env: Env): Promise<CryptoKey> {
  const pepper = env.PASSWORD_PEPPER;
  if (!pepper || pepper.length < 32) throw new HttpError(503, "admin_unavailable", "Painel indisponível.");
  const material = await crypto.subtle.importKey("raw", new TextEncoder().encode(pepper), "HKDF", false, ["deriveKey"]);
  return await crypto.subtle.deriveKey(
    { name: "HKDF", hash: "SHA-256", salt: new TextEncoder().encode("desklume-admin-totp"), info: new TextEncoder().encode("v1") },
    material, { name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]);
}

/** Sealed to the account: a secret copied to another administrator's row does not open. */
async function encryptSecret(env: Env, customerId: string, secret: Uint8Array): Promise<string> {
  const iv = crypto.getRandomValues(new Uint8Array(12));
  const sealed = new Uint8Array(await crypto.subtle.encrypt(
    { name: "AES-GCM", iv, additionalData: new TextEncoder().encode(customerId) }, await secretKey(env), new Uint8Array(secret)));
  const joined = new Uint8Array(iv.length + sealed.length);
  joined.set(iv);
  joined.set(sealed, iv.length);
  return `v1:${btoa(String.fromCharCode(...joined))}`;
}

/** A secret that does not open (changed pepper, damaged or moved row) closes the panel and is recorded. */
async function decryptSecret(ctx: Context, customerId: string, stored: string): Promise<Uint8Array> {
  try {
    if (!stored.startsWith("v1:")) throw new Error("unknown format");
    const joined = Uint8Array.from(atob(stored.slice(3)), (character) => character.charCodeAt(0));
    return new Uint8Array(await crypto.subtle.decrypt(
      { name: "AES-GCM", iv: joined.slice(0, 12), additionalData: new TextEncoder().encode(customerId) },
      await secretKey(ctx.env), joined.slice(12)));
  } catch (error) {
    if (error instanceof HttpError) throw error;
    await audit(ctx, customerId, "totp_secret", customerId, null, "unreadable");
    throw new HttpError(503, "admin_unavailable", "Painel indisponível.");
  }
}

async function enforce(limiter: RateLimiter, key: string): Promise<void> {
  if (!(await limiter.limit({ key })).success) throw new HttpError(429, "rate_limited", "Muitas tentativas. Espere um minuto.");
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}
