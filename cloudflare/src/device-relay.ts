import { DurableObject } from "cloudflare:workers";
import type { Env } from "./env";
import { challengeText, randomToken, verifyChallenge, type AuthRole } from "./identity";

const CHALLENGE_SECONDS = 10;
const ANSWER_SECONDS = 20;
const CALL_SECONDS = 9 * 3600;
const MAXIMUM_UNAUTHENTICATED = 16;
const MAXIMUM_CALLS = 4;
const MAXIMUM_MESSAGE_BYTES = 64 * 1024;
// Enough for the signaling of one session; the tunnel must not become a free data pipe.
const MAXIMUM_CALL_BYTES = 2 * 1024 * 1024;
// Every message counts against the daily quota, however small it is.
const MAXIMUM_CALL_MESSAGES = 2000;

interface Pending {
  state: "challenge";
  role: AuthRole;
  ownId: string;
  targetId: string;
  publicKey: string;
  fingerprint: string;
  nonce: string;
  deadline: number;
}
interface Online { state: "online"; fingerprint: string }
interface Ringing { state: "ringing"; call: string; deadline: number }
interface Bridged { state: "bridged"; call: string; side: "caller" | "answer"; bytes: number; messages: number; deadline: number }
type Attachment = Pending | Online | Ringing | Bridged;

/**
 * One instance per device ID. It keeps the device reachable through the connection the device itself opened, and tunnels
 * opaque bytes between a caller and the device. The two apps run mutual TLS inside the tunnel, so the relay cannot read a
 * session, and answering grants no access: consent happens on the device.
 */
export class DeviceRelay extends DurableObject<Env> {
  async fetch(request: Request): Promise<Response> {
    const role = request.headers.get("x-ajp-role");
    const targetId = request.headers.get("x-ajp-target-id");
    if (!targetId) return new Response(null, { status: 403 });
    if (role === "answer") return await this.answer(request.headers.get("x-ajp-call"));

    const ownId = request.headers.get("x-ajp-own-id");
    const publicKey = request.headers.get("x-ajp-public-key");
    const fingerprint = request.headers.get("x-ajp-fingerprint");
    if ((role !== "device" && role !== "caller") || !ownId || !publicKey || !fingerprint) {
      return new Response(null, { status: 403 });
    }
    if (this.sockets("challenge").length >= MAXIMUM_UNAUTHENTICATED) return new Response(null, { status: 429 });
    const nonce = randomToken();
    const { client, server } = this.accept({
      state: "challenge", role, ownId, targetId, publicKey, fingerprint, nonce, deadline: deadline(CHALLENGE_SECONDS)
    });
    server.send(JSON.stringify({ type: "challenge", nonce }));
    await this.scheduleSweep();
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(socket: WebSocket, message: string | ArrayBuffer): Promise<void> {
    const attachment = read(socket);
    const size = typeof message === "string" ? message.length : message.byteLength;
    if (!attachment || size > MAXIMUM_MESSAGE_BYTES) return this.drop(socket, 1009, "message_too_large");
    switch (attachment.state) {
      case "challenge":
        return await this.authenticate(socket, attachment, message);
      case "bridged":
        return this.relay(socket, attachment, message);
      case "online":
        return this.refuse(socket, message);
      case "ringing":
        return this.drop(socket, 1008, "unexpected_message");
    }
  }

  async webSocketClose(socket: WebSocket): Promise<void> {
    this.drop(socket, 1000, "closed");
  }

  async webSocketError(socket: WebSocket): Promise<void> {
    this.drop(socket, 1011, "error");
  }

  async alarm(): Promise<void> {
    const now = Date.now();
    for (const socket of this.ctx.getWebSockets()) {
      const attachment = read(socket);
      if (attachment && "deadline" in attachment && attachment.deadline <= now) {
        if (attachment.state === "ringing") this.unavailable(socket);
        else this.drop(socket, 1008, "expired");
      }
    }
    await this.scheduleSweep();
  }

  private async authenticate(socket: WebSocket, pending: Pending, message: string | ArrayBuffer): Promise<void> {
    const signature = parseText(message)?.signature;
    const text = challengeText(pending.role, pending.ownId, pending.targetId, pending.nonce);
    const valid = pending.deadline > Date.now() && await verifyChallenge(pending.publicKey, text, signature);
    // Verification yields: a second message must not authenticate the same nonce twice.
    if (read(socket)?.state !== "challenge") return;
    if (!valid) return socket.close(4401, "invalid_signature");
    if (pending.role === "device") {
      for (const previous of this.sockets("online")) previous.close(4409, "replaced");
      write(socket, { state: "online", fingerprint: pending.fingerprint });
      socket.send(JSON.stringify({ type: "online" }));
      return;
    }

    const device = this.sockets("online")[0];
    if (!device) return this.unavailable(socket);
    const bridged = this.sockets("bridged").filter((item) => (read(item) as Bridged).side === "caller").length;
    if (this.sockets("ringing").length + bridged >= MAXIMUM_CALLS) return this.unavailable(socket);
    const call = randomToken();
    write(socket, { state: "ringing", call, deadline: deadline(ANSWER_SECONDS) });
    device.send(JSON.stringify({ type: "call", call, from: pending.ownId, fingerprint: pending.fingerprint }));
    await this.scheduleSweep();
  }

  /** The random call token was sent only to the authenticated device and works once. */
  private async answer(call: string | null): Promise<Response> {
    const caller = this.sockets("ringing").find((item) => (read(item) as Ringing).call === call);
    const device = this.sockets("online")[0];
    if (!call || !caller || !device) return new Response(null, { status: 404 });
    const expires = deadline(CALL_SECONDS);
    const { client } = this.accept({ state: "bridged", call, side: "answer", bytes: 0, messages: 0, deadline: expires });
    write(caller, { state: "bridged", call, side: "caller", bytes: 0, messages: 0, deadline: expires });
    caller.send(JSON.stringify({ type: "ready", fingerprint: (read(device) as Online).fingerprint }));
    await this.scheduleSweep();
    return new Response(null, { status: 101, webSocket: client });
  }

  private relay(socket: WebSocket, attachment: Bridged, message: string | ArrayBuffer): void {
    const peer = this.peerOf(socket, attachment);
    const bytes = attachment.bytes + (typeof message === "string" ? 0 : message.byteLength);
    const messages = attachment.messages + 1;
    if (!peer || typeof message === "string" || bytes > MAXIMUM_CALL_BYTES || messages > MAXIMUM_CALL_MESSAGES) {
      return this.drop(socket, 1008, "call_limit");
    }
    write(socket, { ...attachment, bytes, messages });
    peer.send(message);
  }

  private refuse(socket: WebSocket, message: string | ArrayBuffer): void {
    const data = parseText(message);
    if (data?.type !== "refuse") return this.drop(socket, 1008, "unexpected_message");
    const caller = this.sockets("ringing").find((item) => (read(item) as Ringing).call === data.call);
    if (caller) this.unavailable(caller);
  }

  private unavailable(socket: WebSocket): void {
    socket.send(JSON.stringify({ type: "unavailable" }));
    socket.close(4404, "unavailable");
  }

  private drop(socket: WebSocket, code: number, reason: string): void {
    const attachment = read(socket);
    if (attachment?.state === "bridged") this.peerOf(socket, attachment)?.close(1000, "peer_closed");
    socket.close(code, reason);
  }

  private peerOf(socket: WebSocket, attachment: Bridged): WebSocket | undefined {
    return this.sockets("bridged").find((item) => item !== socket && (read(item) as Bridged).call === attachment.call);
  }

  private sockets(state: Attachment["state"]): WebSocket[] {
    return this.ctx.getWebSockets().filter((item) => item.readyState === WebSocket.OPEN && read(item)?.state === state);
  }

  private accept(attachment: Attachment): { client: WebSocket; server: WebSocket } {
    const pair = new WebSocketPair();
    this.ctx.acceptWebSocket(pair[1]);
    write(pair[1], attachment);
    return { client: pair[0], server: pair[1] };
  }

  private async scheduleSweep(): Promise<void> {
    const deadlines = this.ctx.getWebSockets()
      .filter((item) => item.readyState === WebSocket.OPEN)
      .map(read)
      .flatMap((item) => item && "deadline" in item ? [item.deadline] : []);
    if (deadlines.length > 0) await this.ctx.storage.setAlarm(Math.min(...deadlines));
    else await this.ctx.storage.deleteAlarm();
  }
}

function deadline(seconds: number): number {
  return Date.now() + seconds * 1000;
}

function read(socket: WebSocket): Attachment | null {
  return socket.deserializeAttachment() as Attachment | null;
}

function write(socket: WebSocket, attachment: Attachment): void {
  socket.serializeAttachment(attachment);
}

function parseText(message: string | ArrayBuffer): Record<string, unknown> | null {
  if (typeof message !== "string" || message.length > 1024) return null;
  try {
    const value = JSON.parse(message) as unknown;
    return typeof value === "object" && value !== null ? value as Record<string, unknown> : null;
  } catch {
    return null;
  }
}
