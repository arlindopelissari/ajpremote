import { env } from "cloudflare:workers";
import { createExecutionContext, waitOnExecutionContext } from "cloudflare:test";
import { beforeEach, describe, expect, it } from "vitest";
import worker from "../src/index";
import { deviceProofText, removeExpiredAppSessions } from "../src/licenses";
import { testOutbox } from "../src/mailer";

const origin = "https://remote.example.com";
const password = "senha-forte-123";
let sequence = 0;

interface Pc { id: string; key: CryptoKeyPair; address: string; token: string | null }

interface LicenseAnswer {
  token?: string;
  email?: string;
  license: { payload: string; signature: string };
  devices: { deviceId: string }[];
}

interface LicensePayload {
  v: number; kind: string; deviceId: string; status: string; plan: string | null; deviceLimit: number;
  devicesInUse: number; licenseExpiresAt: number; issuedAt: number; refreshAfterSeconds: number; graceUntil: number;
}

async function send(path: string, body?: unknown, headers: Record<string, string> = {}, address = "203.0.113.200"): Promise<Response> {
  const request = new Request(`${origin}${path}`, {
    method: body === undefined ? "GET" : "POST",
    headers: { "cf-connecting-ip": address, ...(body === undefined ? {} : { "content-type": "application/json" }), ...headers },
    body: body === undefined ? null : JSON.stringify(body)
  });
  const context = createExecutionContext();
  const response = await worker.fetch(request, env, context);
  await waitOnExecutionContext(context);
  return response;
}

async function newPc(temporary = false): Promise<Pc> {
  sequence++;
  const key = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]) as CryptoKeyPair;
  const spki = new Uint8Array(await crypto.subtle.exportKey("spki", key.publicKey) as ArrayBuffer);
  const response = await send("/v1/devices", { publicKey: btoa(String.fromCharCode(...spki)), temporary }, {}, `198.18.0.${sequence % 250}`);
  expect(response.status).toBe(201);
  const { deviceId } = await response.json<{ deviceId: string }>();
  return { id: deviceId, key, address: `198.18.1.${sequence % 250}`, token: null };
}

async function proof(pc: Pc, action: string, extra = "", timestamp = Math.floor(Date.now() / 1000)): Promise<Record<string, unknown>> {
  const signature = new Uint8Array(await crypto.subtle.sign(
    { name: "ECDSA", hash: "SHA-256" }, pc.key.privateKey, new TextEncoder().encode(deviceProofText(action, pc.id, timestamp, extra))));
  return { deviceId: pc.id, timestamp, signature: btoa(String.fromCharCode(...signature)) };
}

async function account(devices: number | null, periodEnd = Math.floor(Date.now() / 1000) + 30 * 86_400): Promise<string> {
  sequence++;
  const email = `licenca${sequence}@exemplo.com.br`;
  const address = `198.18.2.${sequence % 250}`;
  const register = await send("/v1/account/register", { name: "Ana", email, password }, { origin }, address);
  expect(register.status).toBe(202);
  const token = testOutbox.find((mail) => mail.to === email)?.text.match(/#confirmar=([0-9a-f]{64})/)?.[1];
  expect((await send("/v1/account/verify", { token }, { origin }, address)).status).toBe(200);
  if (devices !== null) {
    await env.DB.prepare(
      `INSERT INTO subscriptions (id, customer_id, plan, devices, status, current_period_end, provider, created_at, updated_at)
       SELECT ?1, id, 'annual', ?2, 'active', ?3, 'mercadopago', 1, 1 FROM customers WHERE email = ?4`
    ).bind(crypto.randomUUID(), devices, periodEnd, email).run();
  }
  return email;
}

async function activate(pc: Pc, email: string, secret = password): Promise<Response> {
  const response = await send("/v1/licenses/activate", { email, password: secret, ...(await proof(pc, "activate", email.trim().toLowerCase())) }, {}, pc.address);
  if (response.status === 200) {
    const copy = response.clone();
    pc.token = (await copy.json<LicenseAnswer>()).token ?? null;
  }
  return response;
}

async function verifyLicense(pc: Pc): Promise<Response> {
  return await send("/v1/licenses/verify", await proof(pc, "verify"), { authorization: `Bearer ${pc.token}` }, pc.address);
}

async function releaseSeat(pc: Pc, target: string): Promise<Response> {
  return await send("/v1/licenses/release", { releaseDeviceId: target, ...(await proof(pc, "release", target)) },
    { authorization: `Bearer ${pc.token}` }, pc.address);
}

/** Checks the signature with the public key the app holds, and returns the signed content. */
async function readLicense(response: Response): Promise<LicensePayload> {
  const answer = await response.json<LicenseAnswer>();
  const decode = (value: string) => Uint8Array.from(atob(value.replaceAll("-", "+").replaceAll("_", "/")), (c) => c.charCodeAt(0));
  const publicKey = await crypto.subtle.importKey("spki", decode(env.LICENSE_TEST_PUBLIC_KEY), { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
  const payload = decode(answer.license.payload);
  expect(await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, publicKey, decode(answer.license.signature), payload)).toBe(true);
  return JSON.parse(new TextDecoder().decode(payload)) as LicensePayload;
}

describe("license in the app", () => {
  beforeEach(() => {
    testOutbox.length = 0;
  });

  it("signs a Free license for an account without subscription", async () => {
    const pc = await newPc();
    const email = await account(null);
    const response = await activate(pc, email.toUpperCase());
    expect(response.status).toBe(200);
    expect(pc.token).toMatch(/^[0-9a-f]{64}$/);
    const license = await readLicense(response);
    expect(license).toMatchObject({ v: 1, kind: "desklume-license", deviceId: pc.id, status: "free", deviceLimit: 0, devicesInUse: 0 });
    expect(license.graceUntil - license.issuedAt).toBe(7 * 86_400);
  });

  it("gives seats up to the number bought, and another PC can take one after a release", async () => {
    const email = await account(2);
    const [a, b, c] = [await newPc(), await newPc(), await newPc()];
    expect(await readLicense(await activate(a, email))).toMatchObject({ status: "active", plan: "annual", deviceLimit: 2, devicesInUse: 1 });
    expect(await readLicense(await activate(b, email))).toMatchObject({ status: "active", devicesInUse: 2 });

    const full = await activate(c, email);
    const answer = await full.clone().json<LicenseAnswer>();
    expect(await readLicense(full)).toMatchObject({ status: "device_limit", devicesInUse: 2 });
    expect(answer.devices.map((item) => item.deviceId).sort()).toEqual([a.id, b.id].sort());

    // "Desconectar outro PC": A loses the seat and its sign-in; C takes the seat.
    const released = await releaseSeat(c, a.id);
    expect(released.status).toBe(200);
    expect(await readLicense(released)).toMatchObject({ status: "active", devicesInUse: 2 });
    expect((await verifyLicense(a)).status).toBe(401);
    expect(await readLicense(await verifyLicense(b))).toMatchObject({ status: "active" });
  });

  it("never gives more seats than bought, even with sign-ins at the same time", async () => {
    const email = await account(1);
    const pcs = [await newPc(), await newPc(), await newPc()];
    const licenses = await Promise.all(pcs.map(async (pc) => await readLicense(await activate(pc, email))));
    expect(licenses.filter((license) => license.status === "active")).toHaveLength(1);
  });

  it("leaving the account frees the seat and signs the PC out", async () => {
    const email = await account(1);
    const a = await newPc();
    const b = await newPc();
    await activate(a, email);
    expect(await (await releaseSeat(a, a.id)).json()).toEqual({ status: "signed_out" });
    expect((await verifyLicense(a)).status).toBe(401);
    expect(await readLicense(await activate(b, email))).toMatchObject({ status: "active" });
  });

  it("refuses requests not signed by the PC, from a wrong clock, or with another PC's token", async () => {
    const email = await account(1);
    const a = await newPc();
    const b = await newPc();
    // Signed by B's key while claiming A's ID.
    const forged = { ...(await proof(b, "activate", email)), deviceId: a.id };
    expect((await send("/v1/licenses/activate", { email, password, ...forged })).status).toBe(401);
    // A signature for another action is not accepted.
    expect((await send("/v1/licenses/activate", { email, password, ...(await proof(a, "verify")) })).status).toBe(401);
    const old = await send("/v1/licenses/activate", { email, password, ...(await proof(a, "activate", email, Math.floor(Date.now() / 1000) - 7_200)) });
    expect(await old.json()).toMatchObject({ code: "clock_skew" });
    expect((await activate(a, email, "senha-errada-123")).status).toBe(401);

    await activate(a, email);
    b.token = a.token;
    expect((await verifyLicense(b)).status).toBe(401);
    expect((await send("/v1/licenses/verify", await proof(a, "verify"))).status).toBe(401);
  });

  it("marks an ended subscription as expired", async () => {
    const pc = await newPc();
    const email = await account(1, Math.floor(Date.now() / 1000) - 60);
    expect(await readLicense(await activate(pc, email))).toMatchObject({ status: "expired" });
  });

  it("moves a PC to another account only when that account has a free seat", async () => {
    const first = await account(1);
    const second = await account(1);
    const pc = await newPc();
    const other = await newPc();
    await activate(pc, first);
    await activate(other, second);
    // The second account is full: the PC keeps its seat in the first one.
    expect(await readLicense(await activate(pc, second))).toMatchObject({ status: "device_limit" });
    expect(await readLicense(await activate(pc, first))).toMatchObject({ status: "active" });
    await releaseSeat(other, other.id);
    expect(await readLicense(await activate(pc, second))).toMatchObject({ status: "active" });
    const seats = await env.DB.prepare("SELECT COUNT(*) AS count FROM customer_devices WHERE device_id = ?1 AND released_at IS NULL")
      .bind(pc.id).first<{ count: number }>();
    expect(seats?.count).toBe(1);
  });

  it("limits how often seats of other PCs change hands, but never blocks leaving the account", async () => {
    const email = await account(2);
    const a = await newPc();
    const b = await newPc();
    await activate(a, email);
    await activate(b, email);
    const now = Math.floor(Date.now() / 1000);
    for (let index = 0; index < 10; index++) {
      await env.DB.prepare(
        `INSERT INTO customer_devices (customer_id, device_id, bound_at, last_seen_at, released_at, release_reason)
         SELECT id, ?2, ?3, ?3, ?3, 'user' FROM customers WHERE email = ?1`
      ).bind(email, `9000000000${String(index).padStart(2, "0")}`, now - 86_400).run();
    }
    expect(await (await releaseSeat(b, a.id)).json()).toMatchObject({ code: "too_many_releases" });
    expect(await readLicense(await verifyLicense(a))).toMatchObject({ status: "active" });
    expect(await (await releaseSeat(a, a.id)).json()).toEqual({ status: "signed_out" });
  });

  it("refuses a temporary ID and frees seats of IDs that were removed", async () => {
    const email = await account(1);
    const temporary = await newPc(true);
    expect(await (await activate(temporary, email)).json()).toMatchObject({ code: "temporary_device" });

    const pc = await newPc();
    await activate(pc, email);
    await env.DB.prepare("DELETE FROM devices WHERE id = ?1").bind(pc.id).run();
    await removeExpiredAppSessions(env, Math.floor(Date.now() / 1000));
    const other = await newPc();
    expect(await readLicense(await activate(other, email))).toMatchObject({ status: "active" });
  });

  it("a new password signs the account out of every PC", async () => {
    const email = await account(1);
    const pc = await newPc();
    await activate(pc, email);
    expect((await send("/v1/account/forgot", { email }, { origin })).status).toBe(202);
    const token = testOutbox.filter((mail) => mail.to === email).at(-1)?.text.match(/#nova-senha=([0-9a-f]{64})/)?.[1];
    expect((await send("/v1/account/reset", { token, password: "nova-senha-boa-456" }, { origin })).status).toBe(200);
    expect((await verifyLicense(pc)).status).toBe(401);
  });

});

describe("Free plan", () => {
  it("publishes the policy and the ads", async () => {
    expect(await (await send("/v1/free-policy")).json()).toEqual({
      version: 1, intervalSeconds: 300, pauseSeconds: [10, 20, 30, 50, 180, 360], resetAfterIdleHours: 24
    });
    const { campaigns } = await (await send("/v1/campaigns")).json<{ campaigns: { title: string; targetUrl: string }[] }>();
    expect(campaigns[0]).toMatchObject({ title: "Use o DeskLume sem pausas", targetUrl: "https://remote.ajptech.com.br/conta" });
  });

  it("counts pauses on the server, growing and starting over after a day without use", async () => {
    const pc = await newPc();
    const pause = async () => await (await send("/v1/free-usage", await proof(pc, "free-pause"), {}, pc.address)).json<{ pauseSeconds: number; pauseNumber: number }>();
    const back = async (seconds: number) => await env.DB.prepare("UPDATE free_usage SET last_pause_at = last_pause_at - ?2 WHERE device_id = ?1")
      .bind(pc.id, seconds).run();
    expect(await pause()).toEqual({ pauseNumber: 1, pauseSeconds: 10 });
    // The same pause reported twice counts once.
    expect(await pause()).toEqual({ pauseNumber: 1, pauseSeconds: 10 });
    for (const expected of [20, 30, 50, 180, 360, 360]) {
      await back(301);
      expect((await pause()).pauseSeconds).toBe(expected);
    }
    await back(25 * 3_600);
    expect(await pause()).toEqual({ pauseNumber: 1, pauseSeconds: 10 });
    expect((await send("/v1/free-usage", { ...(await proof(pc, "free-pause")), signature: "x".repeat(88) })).status).toBe(401);
  });
});
