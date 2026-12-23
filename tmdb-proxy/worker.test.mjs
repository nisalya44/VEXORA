import { test } from "node:test";
import assert from "node:assert/strict";
import { gateway, upstream, MAX_BYTES } from "./handler.js";

console.warn = () => {};
const TOKEN = "secret-token-value";
const HMAC = "test-only-hmac-secret-0123456789abcdef";
const limiter = (hit = async () => ({ allowed: true })) => ({ getByName: (name) => ({ hit: (kind) => hit(kind, name) }) });
const env = { TMDB_TOKEN: TOKEN, RATE_LIMIT_HMAC_SECRET: HMAC, RATE_LIMITER: limiter() };
const search = '{"results":[]}';

const request = (path, { headers, ...init } = {}) =>
  new Request("https://proxy.test" + path, { ...init, headers: { "CF-Connecting-IP": "203.0.113.7", ...headers } });

function call(path, { fetcher = async () => new Response(path.startsWith("/search") ? search : '{"id":5}'), init, vars = env, timeout } = {}) {
  return gateway(request(path, init), vars, (p) => upstream(p, vars, fetcher, timeout));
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

test("the limiter gets an HMAC name and the right kind; 429 carries Retry-After", async () => {
  const seen = [];
  const vars = { ...env, RATE_LIMITER: limiter(async (kind, name) => { seen.push([kind, name]); return { allowed: false, retryAfter: 17 }; }) };
  const limited = await call("/search/movie?query=a", { vars });
  assert.equal(limited.status, 429);
  assert.equal(limited.headers.get("Retry-After"), "17");
  assert.equal(limited.headers.get("Cache-Control"), "no-store");
  await call("/movie/5", { vars, init: { headers: { "X-Forwarded-For": "198.51.100.1" } } });
  assert.deepEqual(seen.map(([kind]) => kind), ["search", "details"]);
  assert.match(seen[0][1], /^[0-9a-f]{64}$/);
  assert.equal(seen[0][1], seen[1][1]); // X-Forwarded-For changes nothing
});

test("missing or broken enforcement fails closed with 503, without leaking the IP", async () => {
  const logs = [];
  console.warn = (line) => logs.push(line);
  const boom = async () => { throw new Error("storage failed for 203.0.113.7"); };
  const cases = [
    { vars: { ...env, RATE_LIMITER: undefined } },
    { vars: { ...env, RATE_LIMIT_HMAC_SECRET: undefined } },
    { vars: { ...env, RATE_LIMIT_HMAC_SECRET: "short" } },
    { vars: { ...env, TMDB_TOKEN: HMAC } },
    { vars: { ...env, RATE_LIMITER: limiter(boom) } },
    { vars: { ...env, RATE_LIMITER: limiter(async () => undefined) } },
    { vars: { ...env, RATE_LIMITER: { getByName: () => { throw new Error("unavailable"); } } } },
    { init: { headers: { "CF-Connecting-IP": "" } } },
    { init: { headers: { "CF-Connecting-IP": "junk value" } } },
    { init: { headers: { "CF-Connecting-IP": "", "X-Forwarded-For": "203.0.113.7" } } },
  ];
  for (const options of cases) {
    const fetcher = async () => assert.fail("upstream called");
    assert.equal((await call("/movie/5", { ...options, fetcher })).status, 503);
  }
  console.warn = () => {};
  assert.equal(logs.length, cases.length);
  assert.ok(!logs.join().includes("203.0.113.7") && !logs.join().includes(HMAC));
});

test("invalid requests are rejected before the limiter", async () => {
  const vars = { ...env, RATE_LIMITER: limiter(async () => assert.fail("counted")) };
  assert.equal((await call("/movie/abc", { vars })).status, 400);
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
    await gateway(request("/search/movie?" + q), env, forward);
  }
  assert.equal(paths[0], paths[1]);
});

test("health says nothing about configuration", async () => {
  const response = await call("/health", { vars: {} });
  assert.deepEqual(await response.json(), { status: "ok" });
});

test("image and season routes are allowlisted, validated and rate limited", async () => {
  const kinds = [], urls = [];
  const vars = { ...env, RATE_LIMITER: limiter(async (kind) => { kinds.push(kind); return { allowed: true }; }) };
  const answers = [
    ["/movie/5?append_to_response=images&include_image_language=en,null", '{"id":5,"images":{"posters":[],"backdrops":[]}}'],
    ["/tv/5?append_to_response=images", '{"id":5,"images":{"posters":[],"backdrops":[]}}'],
    ["/tv/5/season/0", '{"season_number":0,"episodes":[]}'],
    ["/tv/5/season/12", '{"season_number":12,"episodes":[]}'],
  ];
  for (const [path, body] of answers) {
    const fetcher = async (url) => { urls.push(url); return new Response(body); };
    assert.equal((await call(path, { vars, fetcher })).status, 200, path);
    assert.equal((await call(path, { vars, fetcher: async () => new Response('{"id":5}') })).status, 502, "shape " + path);
  }
  assert.deepEqual(kinds, Array(8).fill("details"));
  assert.ok(urls[0].endsWith("/movie/5?append_to_response=images&include_image_language=en%2Cnull"));
  assert.equal(urls[0].slice(urls[0].indexOf("?")), urls[1].slice(urls[1].indexOf("?")));
});

test("other image and season requests never reach TMDb", async () => {
  const fetcher = async () => assert.fail("upstream called");
  const cases = [
    ["/movie/5?append_to_response=images,videos", 400], ["/movie/5?include_image_language=en,null", 400],
    ["/movie/5?append_to_response=images&include_image_language=fr", 400], ["/tv/5/season/1?append_to_response=images", 400],
    ["/tv/5/season/01", 404], ["/tv/5/season/1000", 404], ["/tv/0/season/1", 404], ["/tv/2147483648/season/1", 404],
    ["/tv/5/season/1/episode/1", 404], ["/movie/5/season/1", 404], ["/movie/5/images", 404],
  ];
  for (const [path, status] of cases) assert.equal((await call(path, { fetcher })).status, status, path);
});
