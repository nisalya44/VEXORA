// Request checks, rate limiting and the upstream call. No Cloudflare imports, so Node can test it.
const HOST = "https://api.themoviedb.org/3";
export const MAX_BYTES = 2_000_000; // same cap as TmdbClient
export const TIMEOUT_MS = 8_000;    // below the app's 15 s
const MAX_ID = 2_147_483_647;       // the app reads ids as Int32
const TTL = { search: 300, details: 86_400 };

export function reply(status, error, headers = {}) {
  return new Response(JSON.stringify({ error }), {
    status,
    headers: { "Content-Type": "application/json", "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff", ...headers },
  });
}

// Only event names, route kinds and status codes: never URLs, queries, IPs or tokens.
const log = (event, kind, status) => console.warn(JSON.stringify({ event, kind, status }));

// Returns { kind, path } with the query rebuilt in a fixed order, or { error: Response }.
export function parse(url, now = new Date()) {
  const bad = (code) => ({ error: reply(400, code) });
  const search = /^\/search\/(movie|tv)$/.exec(url.pathname);
  const details = /^\/(movie|tv)\/([1-9]\d{0,9})$/.exec(url.pathname);
  const season = /^\/tv\/([1-9]\d{0,9})\/season\/(?:0|[1-9]\d{0,2})$/.exec(url.pathname);
  if (!search && !(details && Number(details[2]) <= MAX_ID) && !(season && Number(season[1]) <= MAX_ID)) {
    return /^\/(movie|tv)\/[^/]*$/.test(url.pathname) ? bad("invalid_id") : { error: reply(404, "not_found") };
  }

  const yearName = search?.[1] === "tv" ? "first_air_date_year" : "year";
  const names = search ? ["query", yearName, "include_adult"] : details ? ["append_to_response", "include_image_language"] : [];
  const params = new Map();
  for (const [name, value] of url.searchParams) {
    if (!names.includes(name) || params.has(name)) return bad("invalid_parameter");
    params.set(name, value);
  }
  if (season) return { kind: "details", path: url.pathname };
  if (details) {
    // Only the exact image request VEXORA makes; anything else would be a free pass to more TMDb data.
    if (params.size === 0) return { kind: "details", path: url.pathname };
    if (params.get("append_to_response") !== "images") return bad("invalid_parameter");
    if ((params.get("include_image_language") ?? "en,null") !== "en,null") return bad("invalid_parameter");
    return { kind: "details", path: `${url.pathname}?${new URLSearchParams({ append_to_response: "images", include_image_language: "en,null" })}` };
  }

  const query = (params.get("query") ?? "").trim();
  if (!query || [...query].length > 200 || /\p{Cc}/u.test(query)) return bad("invalid_query");
  const out = new URLSearchParams({ include_adult: "false", query }); // caller's include_adult is ignored
  const year = params.get(yearName);
  if (year !== undefined) {
    if (!/^\d{4}$/.test(year) || Number(year) < 1870 || Number(year) > now.getUTCFullYear() + 10) return bad("invalid_year");
    out.set(yearName, year);
  }
  out.sort();
  return { kind: "search", path: `${url.pathname}?${out}` };
}

// Durable Object name for this client, or null. The IP itself is never stored or logged.
export async function clientName(ip, secret) {
  if (!/^(?=.*[.:])[0-9a-fA-F:.]{2,45}$/.test(ip ?? "")) return null;
  const bytes = (text) => new TextEncoder().encode(text);
  const key = await crypto.subtle.importKey("raw", bytes(secret), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const mac = new Uint8Array(await crypto.subtle.sign("HMAC", key, bytes(ip.toLowerCase())));
  return Array.from(mac, (b) => b.toString(16).padStart(2, "0")).join("");
}

// Returns null when the request may continue, otherwise the response to send. Fails closed.
async function enforce(request, env, kind) {
  const closed = (event) => { log(event, kind, 503); return reply(503, "unavailable"); };
  const secret = env.RATE_LIMIT_HMAC_SECRET;
  if (!env.RATE_LIMITER) return closed("limiter_missing");
  if (typeof secret !== "string" || secret.length < 32 || secret === env.TMDB_TOKEN) return closed("secret_invalid");
  try {
    // Only Cloudflare's header counts. X-Forwarded-For and anything else from the caller is ignored.
    const name = await clientName(request.headers.get("CF-Connecting-IP"), secret);
    if (!name) return closed("client_unidentified");
    const result = await env.RATE_LIMITER.getByName(name).hit(kind);
    if (result?.allowed === true) return null;
    if (result?.allowed === false) return reply(429, "rate_limited", { "Retry-After": String(result.retryAfter) });
    return closed("limiter_invalid");
  } catch {
    return closed("limiter_failed"); // the error itself is not logged: it may name the object
  }
}

// forward(path) reaches the cached upstream entrypoint.
export async function gateway(request, env, forward) {
  try {
    const url = new URL(request.url);
    if (request.method !== "GET") return reply(405, "method_not_allowed", { Allow: "GET" });
    if (url.pathname === "/health" && !url.search) {
      return new Response('{"status":"ok"}', { headers: { "Content-Type": "application/json", "Cache-Control": "no-store" } });
    }
    const route = parse(url);
    if (route.error) return route.error;

    const limited = await enforce(request, env, route.kind);
    if (limited) return limited;

    return await forward(route.path);
  } catch {
    log("gateway_error", "unknown", 503);
    return reply(503, "unavailable");
  }
}

async function readCapped(response) {
  if (Number(response.headers.get("Content-Length")) > MAX_BYTES) {
    await response.body?.cancel();
    return null;
  }
  const reader = response.body.getReader();
  const chunks = [];
  let size = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    size += value.byteLength;
    if (size > MAX_BYTES) { await reader.cancel(); return null; }
    chunks.push(value);
  }
  return new Blob(chunks).arrayBuffer();
}

function validShape(path, json) {
  if (path.startsWith("/search/")) return Array.isArray(json?.results);
  if (path.includes("/season/")) return Number.isInteger(json?.season_number) && Array.isArray(json.episodes);
  if (!Number.isInteger(json?.id)) return false;
  return !path.includes("append_to_response=images") || (Array.isArray(json.images?.posters) && Array.isArray(json.images?.backdrops));
}

// path comes from parse(). No incoming header is ever forwarded.
export async function upstream(path, env, fetcher = fetch, timeoutMs = TIMEOUT_MS) {
  const kind = path.startsWith("/search/") ? "search" : "details";
  const fail = (event, status, error, headers) => { log(event, kind, status); return reply(status, error, headers); };
  if (!env.TMDB_TOKEN) return fail("token_missing", 503, "unavailable");
  const abort = new AbortController();
  const timer = setTimeout(() => abort.abort(), timeoutMs);
  try {
    const response = await fetcher(HOST + path, {
      headers: { Authorization: `Bearer ${env.TMDB_TOKEN}`, Accept: "application/json" },
      redirect: "manual",
      signal: abort.signal,
    });
    const { status } = response;
    if (status !== 200) {
      await response.body?.cancel();
      if (status === 404) return reply(404, "not_found");
      if (status === 429) return fail("upstream_busy", 429, "rate_limited", { "Retry-After": "60" });
      return fail(`upstream_status_${status}`, 502, "upstream_error");
    }
    const body = await readCapped(response);
    if (body === null) return fail("upstream_too_large", 502, "upstream_error");
    const json = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(body));
    const valid = validShape(path, json);
    if (!valid) return fail("upstream_invalid", 502, "upstream_error");
    return new Response(body, {
      headers: { "Content-Type": "application/json", "Cache-Control": `public, max-age=${TTL[kind]}`, "X-Content-Type-Options": "nosniff" },
    });
  } catch {
    return abort.signal.aborted
      ? fail("upstream_timeout", 504, "upstream_timeout")
      : fail("upstream_failed", 502, "upstream_error");
  } finally {
    clearTimeout(timer);
  }
}
