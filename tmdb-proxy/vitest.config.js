import { cloudflareTest } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

// Runs do/ inside workerd with a real SQLite Durable Object. Values below are test-only.
export default defineConfig({
  plugins: [cloudflareTest({
    wrangler: { configPath: "./wrangler.toml" },
    // The bundled local runtime stops at this date; production keeps the one in wrangler.toml.
    miniflare: { compatibilityDate: "2026-08-22", bindings: { TMDB_TOKEN: "test-token", RATE_LIMIT_HMAC_SECRET: "test-only-hmac-secret-0123456789abcdef" } },
  })],
  test: { include: ["do/**/*.spec.js"] },
});
