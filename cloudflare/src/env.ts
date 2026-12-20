export interface RateLimiter {
  limit(options: { key: string }): Promise<{ success: boolean }>;
}

export interface Env {
  DB: D1Database;
  /** Portable app to download; present only where it is published. */
  ASSETS?: Fetcher;
  DEVICE_RELAY: DurableObjectNamespace;
  REGISTER_LIMIT: RateLimiter;
  CONNECT_LIMIT: RateLimiter;
  CALL_LIMIT: RateLimiter;
  APP_ENV: string;
}
