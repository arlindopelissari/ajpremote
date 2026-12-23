/**
 * Password hashing (ADR 0008): PBKDF2-SHA-256 through WebCrypto, with a per-password salt and a server secret
 * ("pepper") kept outside the database. 100,000 iterations is the most the Workers runtime accepts. The stored
 * format names the algorithm and the iterations, so it can be upgraded at the next login without a reset.
 */
const ALGORITHM = "pbkdf2-sha256";
/** Which server secret was mixed in. A future rotation adds "p2" and keeps "p1" until each user signs in again. */
const PEPPER_ID = "p1";
export const ITERATIONS = 100_000;
const SALT_BYTES = 16;
const HASH_BYTES = 32;
export const MINIMUM_PASSWORD_LENGTH = 10;
export const MAXIMUM_PASSWORD_LENGTH = 128;

const encoder = new TextEncoder();

export async function hashPassword(password: string, pepper: string): Promise<string> {
  const salt = crypto.getRandomValues(new Uint8Array(SALT_BYTES));
  const hash = await derive(password, pepper, salt, ITERATIONS);
  return `${ALGORITHM}$${PEPPER_ID}$${ITERATIONS}$${toBase64(salt)}$${toBase64(hash)}`;
}

/** Constant-time comparison of the derived value. A malformed stored value never matches. */
export async function verifyPassword(password: string, stored: string, pepper: string): Promise<boolean> {
  const [algorithm, pepperId, iterationsText, saltText, hashText] = stored.split("$");
  const iterations = Number(iterationsText);
  if (algorithm !== ALGORITHM || pepperId !== PEPPER_ID || !Number.isInteger(iterations) || iterations < 1 || iterations > ITERATIONS
    || saltText === undefined || hashText === undefined) {
    return false;
  }
  const expected = fromBase64(hashText);
  const actual = await derive(password, pepper, fromBase64(saltText), iterations);
  return expected.byteLength === actual.byteLength && constantTimeEqual(expected, actual);
}

function constantTimeEqual(left: Uint8Array, right: Uint8Array): boolean {
  let difference = 0;
  for (let index = 0; index < left.byteLength; index++) difference |= (left[index] ?? 0) ^ (right[index] ?? 0);
  return difference === 0;
}

/** A login for an unknown e-mail does the same work, so the answer time does not reveal which accounts exist. */
export async function spendEqualTime(password: string, pepper: string): Promise<void> {
  await derive(password, pepper, new Uint8Array(SALT_BYTES), ITERATIONS);
}

async function derive(password: string, pepper: string, salt: Uint8Array<ArrayBuffer>, iterations: number): Promise<Uint8Array> {
  // The pepper is applied first with HMAC: a copy of the database alone is not enough to test guesses.
  const pepperKey = await crypto.subtle.importKey("raw", encoder.encode(pepper), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const peppered = await crypto.subtle.sign("HMAC", pepperKey, encoder.encode(password.normalize("NFC")));
  const key = await crypto.subtle.importKey("raw", peppered, "PBKDF2", false, ["deriveBits"]);
  const bits = await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt, iterations }, key, HASH_BYTES * 8);
  return new Uint8Array(bits);
}

function toBase64(bytes: Uint8Array): string {
  let text = "";
  for (const byte of bytes) text += String.fromCharCode(byte);
  return btoa(text);
}

function fromBase64(text: string): Uint8Array<ArrayBuffer> {
  try {
    return Uint8Array.from(atob(text), (character) => character.charCodeAt(0));
  } catch {
    return new Uint8Array(0);
  }
}
