import { createExecutionContext, waitOnExecutionContext } from "cloudflare:test";
import { describe, expect, it } from "vitest";
import { downloadApp } from "../src/download";

const files: Record<string, BodyInit> = {
  "/app.json": JSON.stringify({ size: 5, sha256: "abc", parts: 2 }),
  "/app-0.bin": new Uint8Array([1, 2, 3]),
  "/app-1.bin": new Uint8Array([4, 5])
};

function assets(available = files): Fetcher {
  return {
    fetch: async (url: string) => {
      const body = available[new URL(url).pathname];
      return body === undefined ? new Response(null, { status: 404 }) : new Response(body);
    }
  } as unknown as Fetcher;
}

describe("download", () => {
  it("joins the parts in order as one attachment", async () => {
    const context = createExecutionContext();
    const response = await downloadApp(new Request("https://x/DeskLume.exe"), assets(), context);
    expect(response.headers.get("content-disposition")).toContain("DeskLume.exe");
    expect(new Uint8Array(await response.arrayBuffer())).toEqual(new Uint8Array([1, 2, 3, 4, 5]));
    await waitOnExecutionContext(context);
  });

  it("fails instead of delivering a truncated file", async () => {
    const { "/app-1.bin": _, ...incomplete } = files;
    const context = createExecutionContext();
    const response = await downloadApp(new Request("https://x/DeskLume.exe"), assets(incomplete), context);
    await expect(response.arrayBuffer()).rejects.toThrow();
    await waitOnExecutionContext(context);
  });

  it("answers HEAD, unchanged files and missing builds without a body", async () => {
    const context = createExecutionContext();
    const head = await downloadApp(new Request("https://x/", { method: "HEAD" }), assets(), context);
    expect(head.headers.get("etag")).toBe('"abc"');
    const cached = await downloadApp(new Request("https://x/", { headers: { "if-none-match": '"abc"' } }), assets(), context);
    expect(cached.status).toBe(304);
    await expect(downloadApp(new Request("https://x/"), undefined, context)).rejects.toMatchObject({ status: 404 });
  });
});
