// One object per client (named by an HMAC of the IP), with one row per request kind.
import { DurableObject } from "cloudflare:workers";

export const WINDOW_MS = 60_000;
export const LIMITS = { search: 30, details: 60 };

export class ClientRateLimiter extends DurableObject {
  now = () => Date.now(); // tests replace this
  ready = false;

  // Fixed window, aligned to the clock minute.
  async hit(kind) {
    if (!Object.hasOwn(LIMITS, kind)) throw new Error("unknown kind");
    const sql = this.ctx.storage.sql;
    if (!this.ready) {
      sql.exec("CREATE TABLE IF NOT EXISTS counters (kind TEXT PRIMARY KEY, start INTEGER NOT NULL, count INTEGER NOT NULL) WITHOUT ROWID");
      this.ready = true;
    }
    const now = this.now();
    const start = now - (now % WINDOW_MS);
    // A single statement checks and counts. A rejected request matches no row, so nothing is written.
    const [row] = sql.exec(
      `INSERT INTO counters (kind, start, count) VALUES (?1, ?2, 1)
       ON CONFLICT (kind) DO UPDATE SET
         count = CASE WHEN start = excluded.start THEN count + 1 ELSE 1 END,
         start = excluded.start
       WHERE start <> excluded.start OR count < ?3
       RETURNING count`,
      kind, start, LIMITS[kind],
    ).toArray();
    if (!row) return { allowed: false, retryAfter: Math.ceil((start + WINDOW_MS - now) / 1000) };
    // Schedule cleanup once per window and kind, so idle clients leave nothing behind.
    if (row.count === 1) await this.ctx.storage.setAlarm(start + 2 * WINDOW_MS);
    return { allowed: true };
  }

  async alarm() {
    this.ready = false;
    await this.ctx.storage.deleteAll();
  }
}
