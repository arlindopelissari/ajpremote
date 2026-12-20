import { HttpError } from "./http";

export const DEVICE_ID_PATTERN = /^[1-9]\d{11}$/;
// DER header of every uncompressed P-256 SubjectPublicKeyInfo; the 64-byte point follows it.
const P256_SPKI_PREFIX = "3059301306072a8648ce3d020106082a8648ce3d03010703420004";
const P256_SPKI_BYTES = 91;

export type AuthRole = "device" | "caller";

export async function parsePublicKey(value: unknown): Promise<{ publicKey: string; fingerprint: string }> {
  if (typeof value !== "string" || value.length !== 124) throw invalidKey();
  const bytes = fromBase64(value);
  if (!bytes || bytes.byteLength !== P256_SPKI_BYTES || !toHex(bytes).startsWith(P256_SPKI_PREFIX)) throw invalidKey();
  try {
    // Rejects points that are not on the curve.
    await importKey(bytes);
  } catch {
    throw invalidKey();
  }
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return { publicKey: toBase64(bytes), fingerprint: toHex(new Uint8Array(digest)) };
}

/** The signed text binds the key to one role, one pair of IDs and one single-use nonce. */
export function challengeText(role: AuthRole, ownId: string, targetId: string, nonce: string): string {
  return `ajp-remote-v1\n${role}\n${ownId}\n${targetId}\n${nonce}`;
}

export async function verifyChallenge(publicKey: string, text: string, signature: unknown): Promise<boolean> {
  if (typeof signature !== "string" || signature.length !== 88) return false;
  const key = fromBase64(publicKey);
  const bytes = fromBase64(signature);
  if (!key || !bytes || bytes.byteLength !== 64) return false;
  return await crypto.subtle.verify(
    { name: "ECDSA", hash: "SHA-256" }, await importKey(key), bytes, new TextEncoder().encode(text));
}

export function randomDeviceId(): string {
  // Rejection sampling keeps every ID equally likely.
  for (;;) {
    const words = crypto.getRandomValues(new Uint32Array(2));
    const value = (words[0]! & 0xff) * 2 ** 32 + words[1]!;
    if (value < 900_000_000_000) return String(100_000_000_000 + value);
  }
}

export function randomToken(): string {
  return toHex(crypto.getRandomValues(new Uint8Array(32)));
}

function importKey(bytes: Uint8Array<ArrayBuffer>): Promise<CryptoKey> {
  return crypto.subtle.importKey("spki", bytes, { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
}

function invalidKey(): HttpError {
  return new HttpError(400, "invalid_public_key", "Chave pública inválida.");
}

function fromBase64(value: string): Uint8Array<ArrayBuffer> | null {
  try {
    return Uint8Array.from(atob(value), (character) => character.charCodeAt(0));
  } catch {
    return null;
  }
}

function toBase64(bytes: Uint8Array): string {
  return btoa(String.fromCharCode(...bytes));
}

function toHex(bytes: Uint8Array): string {
  return Array.from(bytes, (byte) => byte.toString(16).padStart(2, "0")).join("");
}
