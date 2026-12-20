import { env } from "cloudflare:workers";
import { SELF } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import worker from "../src/index";

const origin = "https://remote.example.com";
let addressSequence = 0;

interface Device { id: string; fingerprint: string; publicKey: string; keys: CryptoKeyPair; address: string }

/** Events are queued from the moment the socket is accepted, so none is lost between awaits. */
class Peer {
  private readonly events: unknown[] = [];
  private waiting: ((event: unknown) => void) | null = null;

  constructor(readonly socket: WebSocket) {
    socket.binaryType = "arraybuffer";
    socket.addEventListener("message", (event) => this.push(
      typeof event.data === "string" ? JSON.parse(event.data) : new Uint8Array(event.data as ArrayBuffer)));
    socket.addEventListener("close", (event) => this.push({ closed: event.code }));
    socket.accept();
  }

  private push(event: unknown): void {
    if (this.waiting) {
      const resolve = this.waiting;
      this.waiting = null;
      resolve(event);
    } else this.events.push(event);
  }

  next(): Promise<any> {
    if (this.events.length > 0) return Promise.resolve(this.events.shift());
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("no event")), 4000);
      this.waiting = (event) => { clearTimeout(timer); resolve(event); };
    });
  }
}

function base64(bytes: ArrayBuffer): string {
  return btoa(String.fromCharCode(...new Uint8Array(bytes)));
}

async function register(temporary = false): Promise<Device> {
  const keys = await crypto.subtle.generateKey(
    { name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]) as CryptoKeyPair;
  const spki = await crypto.subtle.exportKey("spki", keys.publicKey) as ArrayBuffer;
  const address = `10.0.0.${++addressSequence}`;
  const publicKey = base64(spki);
  const response = await post({ publicKey, temporary }, address);
  expect(response.status).toBe(201);
  const { deviceId } = await response.json<{ deviceId: string }>();
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", spki));
  const fingerprint = Array.from(digest, (byte) => byte.toString(16).padStart(2, "0")).join("");
  return { id: deviceId, keys, address, publicKey, fingerprint };
}

function post(body: unknown, address: string): Promise<Response> {
  return SELF.fetch(`${origin}/v1/devices`, {
    method: "POST", headers: { "cf-connecting-ip": address }, body: JSON.stringify(body)
  });
}

async function open(path: string, address: string): Promise<Peer> {
  const response = await SELF.fetch(origin + path, { headers: { upgrade: "websocket", "cf-connecting-ip": address } });
  expect(response.status).toBe(101);
  return new Peer(response.webSocket!);
}

async function authenticate(peer: Peer, keys: CryptoKeyPair, role: string, own: string, target: string): Promise<void> {
  const { nonce } = await peer.next();
  const text = new TextEncoder().encode(`ajp-remote-v1\n${role}\n${own}\n${target}\n${nonce}`);
  const signature = await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, keys.privateKey, text);
  peer.socket.send(JSON.stringify({ signature: base64(signature) }));
}

async function goOnline(device: Device): Promise<Peer> {
  const peer = await open(`/v1/device?id=${device.id}`, device.address);
  await authenticate(peer, device.keys, "device", device.id, device.id);
  expect(await peer.next()).toEqual({ type: "online" });
  return peer;
}

async function call(from: Device, to: string): Promise<Peer> {
  const peer = await open(`/v1/call?from=${from.id}&to=${to}`, from.address);
  await authenticate(peer, from.keys, "caller", from.id, to);
  return peer;
}

describe("registration", () => {
  it("gives one stable 12-digit ID per key", async () => {
    const device = await register();
    expect(device.id).toMatch(/^[1-9]\d{11}$/);
    const again = await post({ publicKey: device.publicKey, temporary: false }, "10.1.0.1");
    expect(await again.json()).toEqual({ deviceId: device.id });
  });

  it.each([
    [{}], [null], [{ publicKey: "x", temporary: false }], [{ publicKey: "A".repeat(124), temporary: false }]
  ])("rejects %j", async (body) => {
    expect((await post(body, "10.1.0.2")).status).toBe(400);
  });

  it("limits registrations per address", async () => {
    let status = 0;
    for (let i = 0; i < 32; i++) status = (await post({}, "10.1.0.3")).status;
    expect(status).toBe(429);
  });

  it("forgets unused temporary IDs and never releases a fixed one", async () => {
    const temporary = await register(true);
    const permanent = await register(false);
    await env.DB.prepare("UPDATE devices SET last_seen_at = last_seen_at - 94608000 WHERE id IN (?1, ?2)")
      .bind(temporary.id, permanent.id).run();
    await worker.scheduled({} as ScheduledController, env);
    const rows = await env.DB.prepare("SELECT id FROM devices WHERE id IN (?1, ?2)")
      .bind(temporary.id, permanent.id).all();
    expect(rows.results).toEqual([{ id: permanent.id }]);
  });
});

describe("relay", () => {
  it("tunnels bytes both ways and reports verified identities", async () => {
    const [assisted, technician] = [await register(), await register()];
    const online = await goOnline(assisted);
    const caller = await call(technician, assisted.id);
    const notice = await online.next();
    expect(notice).toEqual({
      type: "call", call: expect.stringMatching(/^[0-9a-f]{64}$/), from: technician.id, fingerprint: technician.fingerprint
    });
    const answerPath = `/v1/answer?id=${assisted.id}&call=${notice.call}`;
    const answer = await open(answerPath, assisted.address);
    expect(await caller.next()).toEqual({ type: "ready", fingerprint: assisted.fingerprint });
    caller.socket.send(new Uint8Array([1, 2]));
    expect(await answer.next()).toEqual(new Uint8Array([1, 2]));
    answer.socket.send(new Uint8Array([3]));
    expect(await caller.next()).toEqual(new Uint8Array([3]));

    // The token works once, and closing one side closes the other.
    expect((await SELF.fetch(origin + answerPath, { headers: { upgrade: "websocket" } })).status).toBe(404);
    caller.socket.close(1000);
    expect(await answer.next()).toMatchObject({ closed: expect.any(Number) });
  });

  it("does not let callers tell an offline ID from one that does not exist", async () => {
    const [offline, technician] = [await register(), await register()];
    for (const target of [offline.id, "999999999999"]) {
      const caller = await call(technician, target);
      expect(await caller.next()).toEqual({ type: "unavailable" });
      expect(await caller.next()).toEqual({ closed: 4404 });
    }
  });

  it("rejects whoever does not own the key", async () => {
    const [victim, attacker] = [await register(), await register()];
    const asDevice = await open(`/v1/device?id=${victim.id}`, attacker.address);
    await authenticate(asDevice, attacker.keys, "device", victim.id, victim.id);
    expect(await asDevice.next()).toEqual({ closed: 4401 });
    const asCaller = await open(`/v1/call?from=${victim.id}&to=${attacker.id}`, attacker.address);
    await authenticate(asCaller, attacker.keys, "caller", victim.id, attacker.id);
    expect(await asCaller.next()).toEqual({ closed: 4401 });
  });

  it("does not accept a signature made for another role or target", async () => {
    const [assisted, technician] = [await register(), await register()];
    const online = await open(`/v1/device?id=${assisted.id}`, assisted.address);
    await authenticate(online, assisted.keys, "caller", assisted.id, assisted.id);
    expect(await online.next()).toEqual({ closed: 4401 });
    const caller = await open(`/v1/call?from=${technician.id}&to=${assisted.id}`, technician.address);
    await authenticate(caller, technician.keys, "caller", technician.id, technician.id);
    expect(await caller.next()).toEqual({ closed: 4401 });
  });

  it("lets the device refuse, and the newest connection replace the previous one", async () => {
    const [assisted, technician] = [await register(), await register()];
    const first = await goOnline(assisted);
    const second = await goOnline(assisted);
    expect(await first.next()).toEqual({ closed: 4409 });
    const caller = await call(technician, assisted.id);
    second.socket.send(JSON.stringify({ type: "refuse", call: (await second.next()).call }));
    expect(await caller.next()).toEqual({ type: "unavailable" });
  });

  it("closes a tunnel used as a data pipe", async () => {
    const [assisted, technician] = [await register(), await register()];
    const online = await goOnline(assisted);
    const caller = await call(technician, assisted.id);
    const answer = await open(`/v1/answer?id=${assisted.id}&call=${(await online.next()).call}`, assisted.address);
    await caller.next();
    for (let i = 0; i < 33; i++) caller.socket.send(new Uint8Array(64 * 1024));
    let event = await answer.next();
    let blocks = 0;
    while (event instanceof Uint8Array) { blocks++; event = await answer.next(); }
    expect(blocks).toBe(32);
    expect(event).toMatchObject({ closed: expect.any(Number) });
  });

  it("closes a tunnel flooded with tiny messages and a device that sends anything else", async () => {
    const [assisted, technician] = [await register(), await register()];
    const online = await goOnline(assisted);
    const caller = await call(technician, assisted.id);
    const answer = await open(`/v1/answer?id=${assisted.id}&call=${(await online.next()).call}`, assisted.address);
    await caller.next();
    for (let i = 0; i < 2001; i++) caller.socket.send(new Uint8Array(1));
    let received = 0;
    while (await answer.next() instanceof Uint8Array) received++;
    expect(received).toBe(2000);
    online.socket.send("{}");
    expect(await online.next()).toEqual({ closed: 1008 });
  });

  it("limits repeated calls to the same person, even from several addresses", async () => {
    const [assisted, technician] = [await register(), await register()];
    let status = 0;
    for (let i = 0; i < 12 && status !== 429; i++) {
      const response = await SELF.fetch(`${origin}/v1/call?from=${technician.id}&to=${assisted.id}`, {
        headers: { upgrade: "websocket", "cf-connecting-ip": `10.2.0.${i}` }
      });
      status = response.status;
      response.webSocket?.accept();
      response.webSocket?.close();
    }
    expect(status).toBe(429);
  });
});

describe("routes", () => {
  it.each([
    ["/v1/health", 200], ["/v1/sessions", 404], ["/v1/device?id=123", 400], ["/v1/device?id=123456789012", 426],
    ["/v1/call?from=123456789012&to=x", 400], ["/v1/answer?id=123456789012&call=x", 426]
  ])("GET %s returns %i", async (path, status) => {
    expect((await SELF.fetch(origin + path)).status).toBe(status);
  });

  it("ignores internal headers sent by a client", async () => {
    const response = await SELF.fetch(`${origin}/v1/device?id=123456789012`, {
      headers: { upgrade: "websocket", "x-ajp-public-key": "forged", "x-ajp-role": "device" }
    });
    expect(response.status).toBe(401);
  });
});
