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
  /** Account requests per network address. */
  AUTH_LIMIT: RateLimiter;
  /** Account requests per e-mail address, known or not, so both behave the same. */
  AUTH_EMAIL_LIMIT: RateLimiter;
  APP_ENV: string;
  /** Worker secret mixed into every password hash; never stored in the database (ADR 0008). */
  PASSWORD_PEPPER?: string;
  /** Worker secrets for the company's SMTP account. */
  SMTP_ADDRESS?: string;
  SMTP_PORT?: string;
  SMTP_DOMAIN?: string;
  SMTP_USERNAME?: string;
  SMTP_PASSWORD?: string;
  MAILER_SENDER_EMAIL?: string;
  /** Worker secret: Mercado Pago access token (ADR 0009). Without it, buying is shown as unavailable. */
  MERCADOPAGO_ACCESS_TOKEN?: string;
  /** "live" only with a production token; anything else shows the page in test mode. */
  PAYMENT_MODE?: string;
  /** Tests point this elsewhere; production uses the default. */
  MERCADOPAGO_API_BASE?: string;
  /** Worker secret: comma-separated e-mails allowed to buy in production while PAYMENT_MODE is "test". */
  PAYMENT_TEST_EMAILS?: string;
  /** Worker secret: Mercado Pago test buyer used as payer while PAYMENT_MODE is "test". */
  PAYMENT_TEST_PAYER_EMAIL?: string;
  /** Worker secret: PKCS#8 (base64) of the ECDSA P-256 key that signs licenses (ADR 0010). The app holds the public key. */
  LICENSE_SIGNING_KEY?: string;
}
