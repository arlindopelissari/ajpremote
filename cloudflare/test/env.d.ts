import type { D1Migration } from "@cloudflare/vitest-plugin";
import type { Env as ApplicationEnv } from "../src/env";

declare global {
  namespace Cloudflare {
    interface Env extends ApplicationEnv {
      TEST_MIGRATIONS: D1Migration[];
      LICENSE_TEST_PUBLIC_KEY: string;
    }
  }
}

export {};
