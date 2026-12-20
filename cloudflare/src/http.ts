export class HttpError extends Error {
  constructor(
    public readonly status: number,
    public readonly code: string,
    message: string
  ) {
    super(message);
  }
}

export function json(data: unknown, status = 200, headers?: HeadersInit): Response {
  const responseHeaders = new Headers(headers);
  responseHeaders.set("content-type", "application/json; charset=utf-8");
  responseHeaders.set("cache-control", "no-store");
  responseHeaders.set("x-content-type-options", "nosniff");
  return new Response(JSON.stringify(data), { status, headers: responseHeaders });
}

export function errorResponse(error: unknown): Response {
  const correlationId = crypto.randomUUID();
  if (error instanceof HttpError) {
    return json({ code: error.code, correlationId }, error.status);
  }
  console.error("request_failed", { correlationId, errorType: error instanceof Error ? error.name : "unknown" });
  return json({ code: "internal_error", correlationId }, 500);
}

export async function readJson(request: Request, maxBytes = 16_384): Promise<unknown> {
  const contentLength = request.headers.get("content-length");
  if (contentLength !== null && Number(contentLength) > maxBytes) {
    throw new HttpError(413, "payload_too_large", "Corpo da requisição excede o limite.");
  }
  const text = await request.text();
  if (new TextEncoder().encode(text).byteLength > maxBytes) {
    throw new HttpError(413, "payload_too_large", "Corpo da requisição excede o limite.");
  }
  try {
    return JSON.parse(text) as unknown;
  } catch {
    throw new HttpError(400, "invalid_json", "JSON inválido.");
  }
}
