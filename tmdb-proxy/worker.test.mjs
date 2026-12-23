import { test } from "node:test";
import assert from "node:assert/strict";
import { gateway, upstream, MAX_BYTES } from "./handler.js";

console.warn = () => {};
const TOKEN = "secret-token-value";
const allow = { limit: async () => ({ success: true }) };
const env = { TMDB_TOKEN: TOKEN, SEARCH_LIMITER: allow, DETAILS_LIMITER: allow };
const search = '{"results":[]}';

function call(path, { fetcher = async () => new Response(path.startsWith("/search") ? search : '{"id":5}'), init, vars = env, timeout } = {}) {
  return gateway(new Request("https://proxy.test" + path, init), vars, (p) => upstream(p, vars, fetcher, timeout));
}

test("valid searches and details reach only TMDb, with the token and no client headers", async () => {
  const seen = [];
  const fetcher = async (url, options) => { seen.push([url, options]); return new Response(url.includes("/search/") ? search : '{"id":5}'); };
  for (const path of ["/search/movie?query=Heat&year=1995&include_adult=true", "/search/tv?query=Dark&first_air_date_year=2017", "/movie/5", "/tv/5"]) {
    assert.equal((await call(path, { fetcher, init: { headers: { "X-Evil": "1" } } })).status, 200, path);
  }
  assert.equal(seen[0][0], "https://api.themoviedb.org/3/search/movie?include_adult=false&query=Heat&year=1995");
  for (const [url, options] of seen) {
    assert.ok(url.startsWith("https://api.themoviedb.org/3/"));
    assert.deepEqual(Object.keys(options.headers), ["Authorization", "Accept"]);
    assert.equal(options.redirect, "manual");
  }
});

test("bad input never reaches TMDb", async () => {
  const fetcher = async () => assert.fail("upstream called");
  const cases = [
    ["/movie/0", 400], ["/movie/-1", 400], ["/movie/abc", 400], ["/movie/2147483648", 400],
    ["/search/movie", 400], ["/search/movie?query=%20", 400], ["/search/movie?query=" + "a".repeat(201), 400],
    ["/search/movie?query=a&year=95", 400], ["/search/movie?query=a&year=1800", 400], ["/search/movie?query=a&year=9999", 400],
    ["/search/tv?query=a&year=2000", 400], ["/search/movie?query=a&page=2", 400], ["/search/movie?query=a&query=b", 400],
    ["/movie/5?append_to_response=videos", 400], ["/person/5", 404], ["/movie/5/videos", 404], ["//evil.test/movie/5", 404],
  ];
  for (const [path, status] of cases) assert.equal((await call(path, { fetcher })).status, status, path);
  for (const method of ["POST", "PUT", "DELETE", "HEAD", "OPTIONS"]) {
    assert.equal((await call("/movie/5", { fetcher, init: { method } })).status, 405, method);
  }
});

test("rate limiting picks the right bucket and key, and fails closed", async () => {
  const keys = [];
  const deny = { limit: async ({ key }) => { keys.push(key); return { success: false }; } };
  const vars = { ...env, SEARCH_LIMITER: deny };
  const limited = await call("/search/movie?query=a", { vars, init: { headers: { "CF-Connecting-IP": "203.0.113.7" } } });
  assert.equal(limited.status, 429);
  assert.deepEqual(await limited.json(), { error: "rate_limited" });
  await call("/search/movie?query=a", { vars });
  await call("/search/movie?query=a", { vars, init: { headers: { "CF-Connecting-IP": "junk value" } } });
  assert.deepEqual(keys, ["203.0.113.7", "unknown", "unknown"]);
  assert.equal((await call("/movie/5", { vars })).status, 200);
  assert.equal((await call("/movie/5", { vars: { TMDB_TOKEN: TOKEN } })).status, 503);
  const broken = { limit: async () => { throw new Error("x"); } };
  assert.equal((await call("/movie/5", { vars: { ...env, DETAILS_LIMITER: broken } })).status, 503);
});

test("upstream problems give generic, uncached errors without the token", async () => {
  const answer = (body, init) => async () => new Response(body, init);
  const cases = [
    [answer(null, { status: 302, headers: { Location: "https://evil.test/" } }), 502],
    [answer(TOKEN, { status: 401 }), 502], [answer("", { status: 403 }), 502], [answer("", { status: 500 }), 502],
    [answer("", { status: 404 }), 404], [answer("", { status: 429 }), 429],
    [answer("nonsense"), 502], [answer("null"), 502], [answer('{"success":false}'), 502],
    [async () => { throw new Error(TOKEN); }, 502],
  ];
  for (const [fetcher, status] of cases) {
    const response = await call("/movie/5", { fetcher });
    assert.equal(response.status, status);
    assert.equal(response.headers.get("Cache-Control"), "no-store");
    assert.ok(!(await response.text()).includes(TOKEN));
  }
});

test("a hanging upstream times out", async () => {
  const fetcher = (url, { signal }) => new Promise((_, reject) => signal.addEventListener("abort", () => reject(signal.reason)));
  assert.equal((await call("/movie/5", { fetcher, timeout: 10 })).status, 504);
});

test("oversized responses are cancelled, by header and while streaming", async () => {
  for (const headers of [{ "Content-Length": String(MAX_BYTES + 1) }, {}]) {
    let cancelled = false, pulls = 0;
    const body = new ReadableStream({
      pull(c) { pulls++; c.enqueue(new Uint8Array(500_000)); },
      cancel() { cancelled = true; },
    });
    assert.equal((await call("/movie/5", { fetcher: async () => new Response(body, { headers }) })).status, 502);
    assert.ok(cancelled);
    assert.ok(pulls < 8);
  }
});

test("success headers set the cache lifetime and hide the token", async () => {
  const short = await call("/search/movie?query=a");
  assert.equal(short.headers.get("Cache-Control"), "public, max-age=300");
  const long = await call("/movie/5");
  assert.equal(long.headers.get("Cache-Control"), "public, max-age=86400");
  assert.ok(!JSON.stringify([...long.headers]).includes(TOKEN));
});

test("equivalent requests normalise to one cache path", async () => {
  const paths = [];
  const forward = async (p) => { paths.push(p); return new Response(); };
  for (const q of ["query=Heat&year=1995", "year=1995&include_adult=true&query=%20Heat%20"]) {
    await gateway(new Request("https://proxy.test/search/movie?" + q), env, forward);
  }
  assert.equal(paths[0], paths[1]);
});

test("health says nothing about configuration", async () => {
  const response = await call("/health", { vars: {} });
  assert.deepEqual(await response.json(), { status: "ok" });
});
