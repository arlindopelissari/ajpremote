import { cloudflareTest, readD1Migrations } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

export default defineConfig({
  plugins: [
    cloudflareTest(async () => ({
      wrangler: { configPath: "./wrangler.jsonc" },
      miniflare: {
        d1Databases: ["DB"],
        bindings: { APP_ENV: "test", TEST_MIGRATIONS: await readD1Migrations("./migrations") }
      }
    }))
  ],
  test: { setupFiles: ["./test/setup.ts"] }
});
