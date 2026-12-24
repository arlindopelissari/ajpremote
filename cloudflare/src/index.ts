import { reconcilePurchases } from "./payments";
import { handleAccount, removeExpiredAccountData } from "./accounts";
import { handleApp, removeExpiredAppSessions } from "./licenses";
import { DeviceRelay } from "./device-relay";
import { downloadApp } from "./download";
import type { Env, RateLimiter } from "./env";
import { errorResponse, HttpError, json, readJson } from "./http";
import { DEVICE_ID_PATTERN, parsePublicKey, randomDeviceId } from "./identity";
import { portalAsset } from "./portal";
import { handleAdmin, removeExpiredAdminSessions } from "./admin";
import { adminAsset } from "./admin-page";

export { DeviceRelay };

const CALL_TOKEN_PATTERN = /^[0-9a-f]{64}$/;
// The second address was published before the product was renamed.
// Older names keep working, so links already shared still download the app.
const DOWNLOAD_PATHS = ["/deskfly.exe", "/desklume.exe", "/ajpremote.exe"];
const DAY_SECONDS = 86_400;

export default {
  async fetch(request: Request, env: Env, context: ExecutionContext): Promise<Response> {
    try {
      const url = new URL(request.url);
      if (DOWNLOAD_PATHS.includes(url.pathname.toLowerCase()) && (request.method === "GET" || request.method === "HEAD")) {
        return await downloadApp(request, env.ASSETS, context);
      }
      const address = request.headers.get("cf-connecting-ip") ?? "unknown";
      if (request.method === "GET" || request.method === "HEAD") {
        const page = portalAsset(url.pathname) ?? adminAsset(url.pathname);
        if (page) return page;
      }
      if (url.pathname.startsWith("/v1/account/")) return await handleAccount(request, env, context, address);
      if (url.pathname.startsWith("/v1/admin/")) return await handleAdmin(request, env, context, address);
      if (url.pathname.startsWith("/v1/licenses/") || ["/v1/free-policy", "/v1/free-usage", "/v1/campaigns"].includes(url.pathname)) {
        return await handleApp(request, env, context, address);
      }
      switch (`${request.method} ${url.pathname}`) {
        case "GET /v1/health":
          return json({ status: "ok", protocolVersion: 1 });
        case "POST /v1/devices":
          await enforce(env.REGISTER_LIMIT, address);
          return await registerDevice(request, env);
        case "GET /v1/device":
          await enforce(env.CONNECT_LIMIT, address);
          return await connectDevice(request, env, requireId(url, "id"));
        case "GET /v1/call":
          await enforce(env.CALL_LIMIT, address);
          return await connectCaller(request, env, requireId(url, "from"), requireId(url, "to"));
        case "GET /v1/answer":
          await enforce(env.CONNECT_LIMIT, address);
          return await connectAnswer(request, env, requireId(url, "id"), url.searchParams.get("call"));
        default:
          throw new HttpError(404, "not_found", "Rota não encontrada.");
      }
    } catch (error) {
      return errorResponse(error);
    }
  },

  async scheduled(_controller: ScheduledController, env: Env): Promise<void> {
    const now = Math.floor(Date.now() / 1000);
    // Each task runs even when another fails.
    const tasks = await Promise.allSettled([removeUnusedDevices(env, now), removeExpiredAccountData(env, now), reconcilePurchases(env, now), removeExpiredAppSessions(env, now),
      removeExpiredAdminSessions(env, now)]);
    for (const task of tasks) {
      if (task.status === "rejected") console.error("scheduled_task_failed", { reason: task.reason instanceof Error ? task.reason.message : "unknown" });
    }
  }
};

/** A fixed ID is never released to someone else. Blocked devices stay, so the same key cannot obtain a new ID. */
async function removeUnusedDevices(env: Env, now: number): Promise<void> {
  await env.DB.prepare(
    "DELETE FROM devices WHERE status = 'active' AND is_temporary = 1 AND last_seen_at < ?1"
  ).bind(now - 2 * DAY_SECONDS).run();
}

/** Returns the same ID for the same key. Ownership of the key is proved on every connection, not here. */
async function registerDevice(request: Request, env: Env): Promise<Response> {
  const body = await readJson(request, 1024) as Record<string, unknown> | null;
  if (typeof body !== "object" || body === null || typeof body.temporary !== "boolean") {
    throw new HttpError(400, "invalid_registration", "Registro inválido.");
  }
  const { publicKey, fingerprint } = await parsePublicKey(body.publicKey);
  const now = Math.floor(Date.now() / 1000);
  for (let attempt = 0; attempt < 5; attempt++) {
    // A known key keeps its ID and may become permanent; the unlikely collision of IDs tries another number.
    await env.DB.prepare(
      `INSERT INTO devices (id, public_key, fingerprint, is_temporary, created_at, last_seen_at)
       VALUES (?1, ?2, ?3, ?4, ?5, ?5)
       ON CONFLICT (id) DO NOTHING
       ON CONFLICT (public_key) DO UPDATE SET is_temporary = min(is_temporary, excluded.is_temporary)`
    ).bind(randomDeviceId(), publicKey, fingerprint, body.temporary ? 1 : 0, now).run();
    const row = await env.DB.prepare("SELECT id, status FROM devices WHERE public_key = ?1")
      .bind(publicKey).first<{ id: string; status: string }>();
    if (row?.status === "blocked") throw new HttpError(403, "device_blocked", "Dispositivo bloqueado.");
    if (row) return json({ deviceId: row.id }, 201);
  }
  throw new HttpError(503, "registration_unavailable", "Não foi possível gerar um ID.");
}

async function connectDevice(request: Request, env: Env, id: string): Promise<Response> {
  requireUpgrade(request);
  const device = await findDevice(env, id);
  if (!device) throw new HttpError(401, "unknown_device", "Dispositivo não registrado.");
  await env.DB.prepare("UPDATE devices SET last_seen_at = unixepoch() WHERE id = ?1").bind(id).run();
  return await forward(request, env, id, {
    role: "device", "own-id": id, "public-key": device.publicKey, fingerprint: device.fingerprint
  });
}

async function connectCaller(request: Request, env: Env, from: string, to: string): Promise<Response> {
  requireUpgrade(request);
  if (from === to) throw new HttpError(400, "invalid_target", "O destino deve ser outro dispositivo.");
  // Per pair as well, so one caller cannot ring the same person repeatedly.
  await enforce(env.CALL_LIMIT, `${from}:${to}`);
  const caller = await findDevice(env, from);
  if (!caller) throw new HttpError(401, "unknown_device", "Dispositivo não registrado.");
  // An unknown target follows the same path as an offline one: callers cannot tell them apart.
  return await forward(request, env, to, {
    role: "caller", "own-id": from, "public-key": caller.publicKey, fingerprint: caller.fingerprint
  });
}

async function connectAnswer(request: Request, env: Env, id: string, call: string | null): Promise<Response> {
  requireUpgrade(request);
  if (!call || !CALL_TOKEN_PATTERN.test(call)) throw new HttpError(400, "invalid_call", "Chamada inválida.");
  return await forward(request, env, id, { role: "answer", call });
}

function findDevice(env: Env, id: string): Promise<{ publicKey: string; fingerprint: string } | null> {
  return env.DB.prepare(
    "SELECT public_key AS publicKey, fingerprint FROM devices WHERE id = ?1 AND status = 'active'"
  ).bind(id).first<{ publicKey: string; fingerprint: string }>();
}

async function forward(request: Request, env: Env, targetId: string, identity: Record<string, string>): Promise<Response> {
  // Fresh headers: nothing sent by the client can pose as an internal identity.
  const headers = new Headers({ upgrade: "websocket", "x-ajp-target-id": targetId });
  for (const [name, value] of Object.entries(identity)) headers.set(`x-ajp-${name}`, value);
  const id = env.DEVICE_RELAY.idFromName(targetId);
  return await env.DEVICE_RELAY.get(id).fetch(new Request(request.url, { headers }));
}

async function enforce(limiter: RateLimiter, key: string): Promise<void> {
  if (!(await limiter.limit({ key })).success) throw new HttpError(429, "rate_limited", "Muitas tentativas.");
}

function requireUpgrade(request: Request): void {
  if (request.headers.get("upgrade")?.toLowerCase() !== "websocket") {
    throw new HttpError(426, "upgrade_required", "Upgrade WebSocket obrigatório.");
  }
}

function requireId(url: URL, name: string): string {
  const value = url.searchParams.get(name);
  if (!value || !DEVICE_ID_PATTERN.test(value)) throw new HttpError(400, "invalid_device_id", "ID inválido.");
  return value;
}
