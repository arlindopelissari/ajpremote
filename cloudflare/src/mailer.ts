import { connect } from "cloudflare:sockets";
import type { Env } from "./env";

export interface Mail {
  to: string;
  subject: string;
  text: string;
}

/** Messages "sent" while APP_ENV is test. Nothing leaves the process in tests. */
export const testOutbox: Mail[] = [];

const SMTP_TIMEOUT_MS = 15_000;
const encoder = new TextEncoder();
const decoder = new TextDecoder();

/** Sends through the company's SMTP account, always over TLS (STARTTLS on 587, or implicit TLS on 465). */
export async function sendMail(env: Env, mail: Mail): Promise<void> {
  if (env.APP_ENV === "test") {
    testOutbox.push(mail);
    return;
  }
  const host = env.SMTP_ADDRESS;
  const port = Number(env.SMTP_PORT);
  const sender = env.MAILER_SENDER_EMAIL;
  if (!host || !sender || !env.SMTP_USERNAME || !env.SMTP_PASSWORD || (port !== 587 && port !== 465)) {
    throw new Error("smtp_not_configured");
  }
  const connection = { socket: connect({ hostname: host, port }, { secureTransport: port === 465 ? "on" : "starttls", allowHalfOpen: false }) };
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => {
      // Closing the socket also ends the pending read of the conversation.
      void connection.socket.close().catch(() => undefined);
      reject(new Error("smtp_timeout"));
    }, SMTP_TIMEOUT_MS);
  });
  try {
    await Promise.race([deliver(env, connection, sender, mail, port), timeout]);
  } finally {
    clearTimeout(timer);
  }
}

async function deliver(env: Env, connection: { socket: Socket }, sender: string, mail: Mail, port: number): Promise<void> {
  let socket = connection.socket;
  let session = new SmtpSession(socket);
  try {
    await session.expect(220);
    const domain = env.SMTP_DOMAIN || "localhost";
    await session.command(`EHLO ${domain}`, 250);
    if (port === 587) {
      await session.command("STARTTLS", 220);
      session.release();
      socket = socket.startTls();
      connection.socket = socket;
      session = new SmtpSession(socket);
      await session.command(`EHLO ${domain}`, 250);
    }
    const credentials = btoa(String.fromCharCode(...encoder.encode(`\0${env.SMTP_USERNAME}\0${env.SMTP_PASSWORD}`)));
    await session.command(`AUTH PLAIN ${credentials}`, 235, "AUTH PLAIN ***");
    await session.command(`MAIL FROM:<${sender}>`, 250);
    await session.command(`RCPT TO:<${mail.to}>`, 250);
    await session.command("DATA", 354);
    await session.send(`${compose(sender, mail)}\r\n.`, 250);
    await session.command("QUIT", 221).catch(() => undefined);
  } finally {
    session.release();
    await socket.close().catch(() => undefined);
  }
}

/** Plain text in UTF-8. Header values come from fixed texts and a validated address, never from raw input. */
function compose(sender: string, mail: Mail): string {
  const body = btoa(String.fromCharCode(...encoder.encode(mail.text))).replace(/.{1,76}/g, "$&\r\n").trimEnd();
  return [
    `From: DeskLume <${sender}>`,
    `To: <${mail.to}>`,
    `Subject: =?UTF-8?B?${btoa(String.fromCharCode(...encoder.encode(mail.subject)))}?=`,
    `Date: ${new Date().toUTCString()}`,
    `Message-ID: <${crypto.randomUUID()}@${sender.split("@")[1] ?? "localhost"}>`,
    "MIME-Version: 1.0",
    "Content-Type: text/plain; charset=utf-8",
    "Content-Transfer-Encoding: base64",
    "",
    body
  ].join("\r\n");
}

class SmtpSession {
  private readonly reader: ReadableStreamDefaultReader<Uint8Array>;
  private readonly writer: WritableStreamDefaultWriter<Uint8Array>;
  private buffer = "";

  constructor(socket: Socket) {
    this.reader = socket.readable.getReader();
    this.writer = socket.writable.getWriter();
  }

  async command(line: string, expected: number, logged = line): Promise<void> {
    await this.writer.write(encoder.encode(`${line}\r\n`));
    await this.expect(expected, logged);
  }

  async send(data: string, expected: number): Promise<void> {
    await this.writer.write(encoder.encode(`${data}\r\n`));
    await this.expect(expected, "DATA body");
  }

  /** Reads one reply (all its lines) and checks the code. Server text is not logged: it may echo input. */
  async expect(expected: number, step = "greeting"): Promise<void> {
    for (;;) {
      const end = this.buffer.indexOf("\r\n");
      if (end >= 0) {
        const line = this.buffer.slice(0, end);
        this.buffer = this.buffer.slice(end + 2);
        if (line.length >= 4 && line[3] === "-") continue;
        const code = Number(line.slice(0, 3));
        if (code !== expected) throw new Error(`smtp_unexpected_reply:${step.split(" ")[0]}:${code}`);
        return;
      }
      const { value, done } = await this.reader.read();
      if (done) throw new Error("smtp_connection_closed");
      this.buffer += decoder.decode(value, { stream: true });
      if (this.buffer.length > 65_536) throw new Error("smtp_reply_too_long");
    }
  }

  release(): void {
    this.reader.releaseLock();
    this.writer.releaseLock();
  }
}
