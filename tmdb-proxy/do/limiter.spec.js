import { env, exports } from "cloudflare:workers";
import { evictDurableObject, runDurableObjectAlarm, runInDurableObject } from "cloudflare:test";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { clientName } from "../handler.js";

const SEARCH = "/search/movie?query=heat";
const DETAILS = "/movie/949";
// A window boundary a day ahead: the real clock never reaches the cleanup alarms during a test.
const BASE = (Math.floor(Date.now() / 60_000) + 1440) * 60_000;
let ips = 0;
let upstreamCalls = 0;

beforeEach(() => {
  upstreamCalls = 0;
  vi.stubGlobal("fetch", async (url) => {
    upstreamCalls++;
    return new Response(String(url).includes("/search/") ? '{"results":[]}' : '{"id":949}');
  });
});
afterEach(() => { vi.unstubAllGlobals(); vi.restoreAllMocks(); });

async function client(at = BASE) {
  const ip = `203.0.113.${++ips}`;
  const stub = env.RATE_LIMITER.getByName(await clientName(ip, env.RATE_LIMIT_HMAC_SECRET));
  const clock = (time) => runInDurableObject(stub, (object) => { object.now = () => time; });
  await clock(at);
  const get = (path) => exports.default.fetch(new Request("https://proxy.test" + path, { headers: { "CF-Connecting-IP": ip } }));
  const statuses = async (path, n) => {
    const out = [];
    for (let i = 0; i < n; i++) { const r = await get(path); await r.arrayBuffer(); out.push(r.status); }
    return out;
  };
  return { ip, stub, clock, get, statuses };
}
const expected = (ok, limited) => [...Array(ok).fill(200), ...Array(limited).fill(429)];

describe("ClientRateLimiter", () => {
  it("allows 30 searches and 60 details, counted separately", async () => {
    const c = await client();
    expect(await c.statuses(SEARCH, 31)).toEqual(expected(30, 1));
    expect(await c.statuses(DETAILS, 61)).toEqual(expected(60, 1));
  });

  it("gives each client its own counters", async () => {
    const a = await client();
    await a.statuses(SEARCH, 30);
    const b = await client();
    expect(await b.statuses(SEARCH, 1)).toEqual([200]);
    expect(await a.statuses(SEARCH, 1)).toEqual([429]);
  });

  it("admits exactly 30 of 50 simultaneous searches", async () => {
    const c = await client();
    const responses = await Promise.all(Array.from({ length: 50 }, () => c.get(SEARCH)));
    const statuses = responses.map((r) => r.status);
    expect(statuses.filter((s) => s === 200)).toHaveLength(30);
    expect(statuses.filter((s) => s === 429)).toHaveLength(20);
    expect(upstreamCalls).toBeLessThanOrEqual(30);
  });

  it("reports Retry-After and resets at the next window", async () => {
    const c = await client(BASE + 12_500);
    await c.statuses(SEARCH, 30);
    expect((await c.get(SEARCH)).headers.get("Retry-After")).toBe("48");
    await c.clock(BASE + 59_999);
    expect((await c.get(SEARCH)).headers.get("Retry-After")).toBe("1");
    await c.clock(BASE + 60_000);
    expect(await c.statuses(SEARCH, 31)).toEqual(expected(30, 1)); // boundary burst is possible
  });

  it("keeps counters across an eviction", async () => {
    const c = await client();
    await c.statuses(SEARCH, 30);
    await evictDurableObject(c.stub);
    await c.clock(BASE);
    expect(await c.statuses(SEARCH, 1)).toEqual([429]);
  });

  it("stores only counters, and no IP in storage, object name or logs", async () => {
    const logged = [];
    for (const level of ["log", "info", "warn", "error"]) vi.spyOn(console, level).mockImplementation((...a) => logged.push(a));
    const c = await client();
    await c.statuses(SEARCH, 31);
    await c.statuses(DETAILS, 1);
    await runInDurableObject(c.stub, (object, state) => {
      const rows = state.storage.sql.exec("SELECT * FROM counters ORDER BY kind").toArray();
      expect(rows).toEqual([{ kind: "details", start: BASE, count: 1 }, { kind: "search", start: BASE, count: 30 }]);
      expect(state.id.name).toMatch(/^[0-9a-f]{64}$/);
    });
    expect(JSON.stringify(logged)).not.toContain(c.ip);
  });

  it("deletes its storage when the cleanup alarm runs, then works again", async () => {
    const c = await client();
    await c.statuses(SEARCH, 1);
    expect(await runDurableObjectAlarm(c.stub)).toBe(true);
    await runInDurableObject(c.stub, (object, state) => {
      expect(state.storage.sql.exec("SELECT name FROM sqlite_master WHERE name = 'counters'").toArray()).toEqual([]);
    });
    expect(await c.statuses(SEARCH, 1)).toEqual([200]);
  });

  it("counts requests whether or not the answer comes from cache", async () => {
    // Local runs may not engage Workers Caching; the limiter sits in front of it either way.
    const c = await client();
    expect(await c.statuses(DETAILS, 61)).toEqual(expected(60, 1));
    expect(upstreamCalls).toBeLessThanOrEqual(60);
  });

  it("counts image and season lookups against the details limit", async () => {
    vi.stubGlobal("fetch", async () => new Response('{"season_number":1,"episodes":[]}'));
    const c = await client();
    expect(await c.statuses("/tv/1/season/1", 60)).toEqual(expected(60, 0));
    expect(await c.statuses("/movie/5?append_to_response=images", 1)).toEqual([429]);
  });
});
