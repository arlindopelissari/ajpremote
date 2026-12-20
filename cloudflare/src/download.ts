import { HttpError } from "./http";

interface Manifest { size: number; sha256: string; parts: number }

/** Streams the portable app as one file. It is stored in parts because static assets are limited to 25 MiB each. */
export async function downloadApp(request: Request, assets: Fetcher | undefined, context: ExecutionContext): Promise<Response> {
  if (!assets) throw new HttpError(404, "not_found", "Download indisponível.");
  const manifest = await (await fetchAsset(assets, "app.json")).json<Manifest>();
  const etag = `"${manifest.sha256}"`;
  const headers = {
    "content-type": "application/octet-stream",
    "content-disposition": 'attachment; filename="DeskLume.exe"',
    "cache-control": "no-cache, no-transform",
    "x-content-type-options": "nosniff",
    etag
  };
  if (request.headers.get("if-none-match") === etag) return new Response(null, { status: 304, headers });
  if (request.method === "HEAD") {
    return new Response(null, { headers: { ...headers, "content-length": String(manifest.size) } });
  }
  // A fixed length makes a truncated download fail instead of looking complete.
  const { readable, writable } = new FixedLengthStream(manifest.size);
  context.waitUntil(copyParts(assets, manifest.parts, writable).catch(() => undefined));
  return new Response(readable, { headers });
}

async function copyParts(assets: Fetcher, parts: number, target: WritableStream): Promise<void> {
  try {
    for (let part = 0; part < parts; part++) {
      const { body } = await fetchAsset(assets, `app-${part}.bin`);
      await body!.pipeTo(target, { preventClose: true });
    }
    await target.close();
  } catch (error) {
    await target.abort(error);
  }
}

async function fetchAsset(assets: Fetcher, name: string): Promise<Response> {
  const response = await assets.fetch(`https://assets.local/${name}`);
  if (!response.ok) throw new HttpError(404, "not_found", "Download indisponível.");
  return response;
}
