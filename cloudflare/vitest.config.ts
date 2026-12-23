import { cloudflareTest, readD1Migrations } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

export default defineConfig({
  plugins: [
    cloudflareTest(async () => ({
      wrangler: { configPath: "./wrangler.jsonc" },
      miniflare: {
        d1Databases: ["DB"],
        bindings: { APP_ENV: "test", PASSWORD_PEPPER: "test-pepper-0123456789abcdef0123456789", MERCADOPAGO_ACCESS_TOKEN: "TEST-token", MERCADOPAGO_API_BASE: "https://mp.test", LICENSE_SIGNING_KEY: "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQgNMSu7ICRjdVCgYrgSfHbha18M9CaL+92LpsF6lP+DLahRANCAAQ2YpKbKaPCA2iENzQETXomPkxS/7y5KoXVmx/r2NAsu+tPdq4GLLz+DsruhN7tO6n/SGC52FMWigauKud5l3oN", LICENSE_TEST_PUBLIC_KEY: "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAENmKSmymjwgNohDc0BE16Jj5MUv+8uSqF1Zsf69jQLLvrT3auBiy8/g7K7oTe7Tup/0hgudhTFooGrirneZd6DQ==", TEST_MIGRATIONS: await readD1Migrations("./migrations") }
      }
    }))
  ],
  test: { setupFiles: ["./test/setup.ts"] }
});
