import { limiterKey, randomToken, recordAudit, sha256, verifyAppCredentials } from "./accounts";
import type { Env, RateLimiter } from "./env";
import { HttpError, json, readJson } from "./http";
import { DEVICE_ID_PATTERN, verifyChallenge } from "./identity";

/**
 * The license in the app and the Free plan (ADR 0010).
 *
 * - Every request from the app is signed with the PC's own key (the one behind its ID), so a copied token or license
 *   does not work on another PC.
 * - The server decides the license and signs the answer (ECDSA P-256); the app only checks the signature.
 * - The seats of a license are taken in one statement each, so two PCs at once never pass the limit.
 */
const APP_SESSION_SECONDS = 30 * 86_400;
const REFRESH_AFTER_SECONDS = 6 * 3_600;
/** How long the app may keep using a signed license without reaching the server. */
const GRACE_SECONDS = 7 * 86_400;
/** The PC's clock may be off by this much. A replayed request only yields a license for that same PC. */
const CLOCK_WINDOW_SECONDS = 3_600;
const RELEASES_PER_30_DAYS = 10;
/** A second pause report this soon after the last one is the same pause. */
const PAUSE_DEBOUNCE_SECONDS = 60;
const TOKEN_PATTERN = /^[0-9a-f]{64}$/;

export interface FreePolicy {
  version: number;
  intervalSeconds: number;
  pauseSeconds: number[];
  resetAfterIdleHours: number;
}

export const DEFAULT_FREE_POLICY: FreePolicy = {
  version: 1, intervalSeconds: 300, pauseSeconds: [10, 20, 30, 50, 180, 360], resetAfterIdleHours: 24
};

interface Subscription {
  plan: string;
  devices: number;
  currentPeriodEnd: number;
}

interface AppSession {
  customerId: string;
  email: string;
}

export async function handleApp(request: Request, env: Env, context: ExecutionContext, address: string): Promise<Response> {
  const url = new URL(request.url);
  switch (`${request.method} ${url.pathname}`) {
    case "GET /v1/free-policy":
      return json(await readFreePolicy(env));
    case "GET /v1/campaigns":
      return json({ campaigns: await readCampaigns(env) });
    case "POST /v1/licenses/activate":
      await enforce(env.AUTH_LIMIT, limiterKey(address));
      return await activate(request, env, context, address);
    case "POST /v1/licenses/verify":
      await enforce(env.CONNECT_LIMIT, limiterKey(address));
      return await verify(request, env);
    case "POST /v1/licenses/release":
      await enforce(env.AUTH_LIMIT, limiterKey(address));
      return await release(request, env, address);
    case "POST /v1/free-usage":
      await enforce(env.CONNECT_LIMIT, limiterKey(address));
      return await reportPause(request, env);
    default:
      throw new HttpError(404, "not_found", "Rota não encontrada.");
  }
}

/** Daily cron: app sign-ins not used for 30 days, and seats of IDs that no longer exist (temporary IDs removed). */
export async function removeExpiredAppSessions(env: Env, now: number): Promise<void> {
  await env.DB.batch([
    env.DB.prepare("DELETE FROM app_sessions WHERE expires_at < ?1").bind(now),
    env.DB.prepare(
      `UPDATE customer_devices SET released_at = ?1, release_reason = 'device_removed'
       WHERE released_at IS NULL AND device_id NOT IN (SELECT id FROM devices)`
    ).bind(now)
  ]);
}

/** Text the PC signs; the prefix keeps the signature from being valid for anything else. */
export function deviceProofText(action: string, deviceId: string, timestamp: number, extra: string): string {
  return `desklume-app-v1\n${action}\n${deviceId}\n${timestamp}\n${extra}`;
}

async function activate(request: Request, env: Env, context: ExecutionContext, address: string): Promise<Response> {
  const body = await readBody(request);
  const email = typeof body.email === "string" ? body.email.trim().toLowerCase() : "";
  const deviceId = await proveDevice(env, body, "activate", email);
  const temporary = await env.DB.prepare("SELECT is_temporary AS temporary FROM devices WHERE id = ?1").bind(deviceId)
    .first<{ temporary: number }>();
  // A temporary ID changes on every start: it would leave a seat behind each time.
  if (temporary?.temporary) throw new HttpError(409, "temporary_device", "Este PC está com um ID temporário. Feche e abra o DeskLume de novo.");
  const customer = await verifyAppCredentials(request, env, context, address, body.email, body.password);
  const token = randomToken();
  const now = nowSeconds();
  // One sign-in per PC: a new one replaces the previous, whatever the account.
  await env.DB.batch([
    env.DB.prepare("DELETE FROM app_sessions WHERE device_id = ?1").bind(deviceId),
    env.DB.prepare(
      "INSERT INTO app_sessions (token_hash, customer_id, device_id, created_at, last_seen_at, expires_at) VALUES (?1, ?2, ?3, ?4, ?4, ?5)"
    ).bind(await sha256(token), customer.id, deviceId, now, now + APP_SESSION_SECONDS)
  ]);
  return json({ token, email: customer.email, ...(await issueLicense(env, customer.id, deviceId, now)) });
}

async function verify(request: Request, env: Env): Promise<Response> {
  const body = await readBody(request);
  const deviceId = await proveDevice(env, body, "verify", "");
  const session = await requireSession(env, request, deviceId);
  return json({ email: session.email, ...(await issueLicense(env, session.customerId, deviceId, nowSeconds())) });
}

/** Frees a seat: another PC of the account ("Desconectar outro PC"), or this one (leaving the account). */
async function release(request: Request, env: Env, address: string): Promise<Response> {
  const body = await readBody(request);
  const target = body.releaseDeviceId;
  if (typeof target !== "string" || !DEVICE_ID_PATTERN.test(target)) throw new HttpError(400, "invalid_device", "PC inválido.");
  const deviceId = await proveDevice(env, body, "release", target);
  const session = await requireSession(env, request, deviceId);
  const now = nowSeconds();
  const binding = await env.DB.prepare(
    "SELECT id FROM customer_devices WHERE customer_id = ?1 AND device_id = ?2 AND released_at IS NULL"
  ).bind(session.customerId, target).first<{ id: number }>();
  const self = target === deviceId;
  // Seats of other PCs move only a few times a month: a PC offline keeps its signed license for days. Leaving the
  // account on this PC is always allowed and not counted. The limit is checked in the same statement that releases.
  const released = await env.DB.prepare(
    `UPDATE customer_devices SET released_at = ?2, release_reason = ?3 WHERE id = ?1 AND released_at IS NULL
       AND (?3 = 'self' OR (SELECT COUNT(*) FROM customer_devices WHERE customer_id = ?4 AND release_reason = 'user' AND released_at > ?5) < ?6)`
  ).bind(binding?.id ?? -1, now, self ? "self" : "user", session.customerId, now - 30 * 86_400, RELEASES_PER_30_DAYS).run();
  if (binding && released.meta.changes === 0) {
    throw new HttpError(429, "too_many_releases", "Limite de trocas de PC do mês atingido. Fale com o suporte.");
  }
  // The released PC is signed out of this account.
  await env.DB.prepare("DELETE FROM app_sessions WHERE customer_id = ?1 AND device_id = ?2").bind(session.customerId, target).run();
  await recordAudit(env, address, session.customerId, "device_release", self ? "self" : "other");
  if (self) return json({ status: "signed_out" });
  return json({ email: session.email, ...(await issueLicense(env, session.customerId, deviceId, now)) });
}

/** Starts a Free pause: the server keeps the count, so the sequence survives reopening the app. */
async function reportPause(request: Request, env: Env): Promise<Response> {
  const body = await readBody(request);
  const deviceId = await proveDevice(env, body, "free-pause", "");
  const policy = await readFreePolicy(env);
  const now = nowSeconds();
  const row = await env.DB.prepare(
    `INSERT INTO free_usage (device_id, pauses, last_pause_at) VALUES (?1, 1, ?2)
     ON CONFLICT (device_id) DO UPDATE SET
       pauses = CASE WHEN last_pause_at < ?3 THEN 1 WHEN last_pause_at > ?4 THEN pauses ELSE pauses + 1 END,
       last_pause_at = CASE WHEN last_pause_at > ?4 AND last_pause_at >= ?3 THEN last_pause_at ELSE ?2 END
     RETURNING pauses`
  ).bind(deviceId, now, now - policy.resetAfterIdleHours * 3_600, now - PAUSE_DEBOUNCE_SECONDS).first<{ pauses: number }>();
  const pauses = Math.max(1, row?.pauses ?? 1);
  const seconds = policy.pauseSeconds[Math.min(pauses, policy.pauseSeconds.length) - 1] ?? policy.pauseSeconds[0] ?? 10;
  return json({ pauseNumber: pauses, pauseSeconds: seconds });
}

/**
 * Builds and signs the license for this PC. With an active subscription the PC takes a seat if one is free; a PC that
 * held a seat of another account moves to this one only when it gets the seat.
 */
async function issueLicense(env: Env, customerId: string, deviceId: string, now: number): Promise<{
  license: { payload: string; signature: string };
  devices: { deviceId: string; boundAt: number; lastSeenAt: number }[];
}> {
  const subscription = await env.DB.prepare(
    `SELECT plan, devices, current_period_end AS currentPeriodEnd FROM subscriptions
     WHERE customer_id = ?1 AND status = 'active'`
  ).bind(customerId).first<Subscription>();
  let status: "active" | "expired" | "free" | "device_limit";
  if (!subscription) {
    status = "free";
  } else if (subscription.currentPeriodEnd <= now) {
    status = "expired";
  } else {
    const hasRoom = "(SELECT COUNT(*) FROM customer_devices WHERE customer_id = ?1 AND released_at IS NULL) < ?4";
    const holdsSeat = "EXISTS (SELECT 1 FROM customer_devices WHERE customer_id = ?1 AND device_id = ?2 AND released_at IS NULL)";
    await env.DB.batch([
      env.DB.prepare(
        `UPDATE customer_devices SET released_at = ?3, release_reason = 'other_account'
         WHERE device_id = ?2 AND customer_id <> ?1 AND released_at IS NULL AND ${hasRoom}`
      ).bind(customerId, deviceId, now, subscription.devices),
      env.DB.prepare(
        `INSERT INTO customer_devices (customer_id, device_id, bound_at, last_seen_at)
         SELECT ?1, ?2, ?3, ?3 WHERE NOT ${holdsSeat} AND ${hasRoom}
           AND NOT EXISTS (SELECT 1 FROM customer_devices WHERE device_id = ?2 AND released_at IS NULL)`
      ).bind(customerId, deviceId, now, subscription.devices),
      env.DB.prepare("UPDATE customer_devices SET last_seen_at = ?3 WHERE customer_id = ?1 AND device_id = ?2 AND released_at IS NULL")
        .bind(customerId, deviceId, now)
    ]);
    const seat = await env.DB.prepare(`SELECT ${holdsSeat} AS held`)
      .bind(customerId, deviceId).first<{ held: number }>();
    status = seat?.held ? "active" : "device_limit";
  }
  const { results: devices } = await env.DB.prepare(
    `SELECT device_id AS deviceId, bound_at AS boundAt, last_seen_at AS lastSeenAt FROM customer_devices
     WHERE customer_id = ?1 AND released_at IS NULL ORDER BY last_seen_at DESC LIMIT 50`
  ).bind(customerId).all<{ deviceId: string; boundAt: number; lastSeenAt: number }>();
  const payload = {
    v: 1,
    kind: "desklume-license",
    customerId,
    deviceId,
    status,
    plan: subscription?.plan ?? null,
    deviceLimit: subscription?.devices ?? 0,
    devicesInUse: devices.length,
    licenseExpiresAt: subscription?.currentPeriodEnd ?? 0,
    issuedAt: now,
    refreshAfterSeconds: REFRESH_AFTER_SECONDS,
    graceUntil: now + GRACE_SECONDS
  };
  return { license: await sign(env, payload), devices };
}

async function proveDevice(env: Env, body: Record<string, unknown>, action: string, extra: string): Promise<string> {
  const deviceId = body.deviceId;
  const timestamp = body.timestamp;
  if (typeof deviceId !== "string" || !DEVICE_ID_PATTERN.test(deviceId)) throw new HttpError(400, "invalid_device", "PC inválido.");
  if (typeof timestamp !== "number" || !Number.isInteger(timestamp)) throw new HttpError(400, "invalid_request", "Pedido inválido.");
  if (Math.abs(timestamp - nowSeconds()) > CLOCK_WINDOW_SECONDS) {
    throw new HttpError(401, "clock_skew", "O relógio deste PC está errado. Acerte a data e a hora do Windows.");
  }
  const device = await env.DB.prepare("SELECT public_key AS publicKey FROM devices WHERE id = ?1 AND status = 'active'")
    .bind(deviceId).first<{ publicKey: string }>();
  if (!device || !(await verifyChallenge(device.publicKey, deviceProofText(action, deviceId, timestamp, extra), body.signature))) {
    throw new HttpError(401, "device_not_verified", "Este PC não foi reconhecido.");
  }
  return deviceId;
}

async function requireSession(env: Env, request: Request, deviceId: string): Promise<AppSession> {
  const header = request.headers.get("authorization") ?? "";
  const token = header.startsWith("Bearer ") ? header.slice(7) : "";
  if (!TOKEN_PATTERN.test(token)) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  const now = nowSeconds();
  const hash = await sha256(token);
  const session = await env.DB.prepare(
    `SELECT s.customer_id AS customerId, c.email AS email FROM app_sessions s JOIN customers c ON c.id = s.customer_id
     WHERE s.token_hash = ?1 AND s.device_id = ?2 AND s.expires_at > ?3 AND c.status = 'active'`
  ).bind(hash, deviceId, now).first<AppSession>();
  if (!session) throw new HttpError(401, "signed_out", "Entre na sua conta.");
  // Kept while used: 30 days from the last check.
  await env.DB.prepare("UPDATE app_sessions SET last_seen_at = ?2, expires_at = ?3 WHERE token_hash = ?1")
    .bind(hash, now, now + APP_SESSION_SECONDS).run();
  return session;
}

export async function readFreePolicy(env: Env): Promise<FreePolicy> {
  const row = await env.DB.prepare("SELECT value FROM settings WHERE key = 'free_policy'").first<{ value: string }>();
  try {
    const value = JSON.parse(row?.value ?? "") as Partial<FreePolicy>;
    const valid = Number.isInteger(value.version) && Number.isInteger(value.intervalSeconds) && value.intervalSeconds! >= 60
      && Array.isArray(value.pauseSeconds) && value.pauseSeconds.length >= 1 && value.pauseSeconds.length <= 20
      && value.pauseSeconds.every((item) => Number.isInteger(item) && item >= 1 && item <= 3_600)
      && Number.isInteger(value.resetAfterIdleHours) && value.resetAfterIdleHours! >= 1;
    return valid ? value as FreePolicy : DEFAULT_FREE_POLICY;
  } catch {
    return DEFAULT_FREE_POLICY;
  }
}

async function readCampaigns(env: Env): Promise<unknown[]> {
  const now = nowSeconds();
  const { results } = await env.DB.prepare(
    `SELECT id, title, body, button_text AS buttonText, target_url AS targetUrl, image_url AS imageUrl, ends_at AS endsAt
     FROM campaigns WHERE active = 1 AND starts_at <= ?1 AND (ends_at IS NULL OR ends_at > ?1)
     ORDER BY priority DESC, starts_at DESC LIMIT 5`
  ).bind(now).all();
  return results;
}

let cachedKey: { secret: string; key: Promise<CryptoKey> } | null = null;

async function sign(env: Env, payload: unknown): Promise<{ payload: string; signature: string }> {
  const secret = env.LICENSE_SIGNING_KEY;
  if (!secret) throw new HttpError(503, "licenses_unavailable", "Licenças indisponíveis no momento.");
  if (cachedKey?.secret !== secret) {
    const bytes = Uint8Array.from(atob(secret), (character) => character.charCodeAt(0));
    cachedKey = { secret, key: crypto.subtle.importKey("pkcs8", bytes, { name: "ECDSA", namedCurve: "P-256" }, false, ["sign"]) };
  }
  const data = new TextEncoder().encode(JSON.stringify(payload));
  const signature = new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, await cachedKey.key, data));
  return { payload: base64Url(data), signature: base64Url(signature) };
}

function base64Url(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

async function readBody(request: Request): Promise<Record<string, unknown>> {
  const body = await readJson(request, 4_096);
  if (typeof body !== "object" || body === null || Array.isArray(body)) throw new HttpError(400, "invalid_request", "Pedido inválido.");
  return body as Record<string, unknown>;
}

async function enforce(limiter: RateLimiter, key: string): Promise<void> {
  if (!(await limiter.limit({ key })).success) throw new HttpError(429, "rate_limited", "Muitas tentativas. Espere um minuto.");
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}
