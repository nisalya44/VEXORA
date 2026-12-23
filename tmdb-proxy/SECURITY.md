# TMDb proxy: security (Phase 7P)

**Status:** tested locally only. Not deployed, and the live Worker has not been probed.

## Behaviour
- Routes: `GET /search/movie`, `/search/tv`, `/movie/{id}`, `/tv/{id}`, `/health`. Other routes get 404, other methods 405.
- IDs are 1 to 2147483647. Search needs `query` (1-200 characters, no control characters). Optional `year` (movie) or `first_air_date_year` (TV), 1870 to current year + 10. `include_adult` is accepted and always sent as `false`. Other or repeated parameters get 400.
- Upstream is only `https://api.themoviedb.org`. Redirects are rejected, no client header is forwarded, timeout 8 s, response limit 2,000,000 bytes (header and streamed), JSON shape checked.
- Errors are `{"error":"code"}` with `no-store`. Upstream 404 stays 404, 429 stays 429, 401/403/5xx and bad responses become 502, timeouts 504.
- Logs hold only event, route kind and status. Invocation logs are off because they record URLs.
- There is no client authentication: a secret inside a desktop app is not secret.

## Required configuration (`wrangler.toml`)
- Rate limit bindings `SEARCH_LIMITER` (30/60 s) and `DETAILS_LIMITER` (60/60 s), per client IP. Without them lookups return 503.
- Secret `TMDB_TOKEN`.
- Workers Caching: off for the default entrypoint (so checks and limits always run), on for `TmdbUpstream`.
- The Worker is now two files (`worker.js`, `handler.js`), so deploy with Wrangler, not the dashboard editor.

## Caching
Search results are cached for 5 minutes and details for 24 hours. Errors are not cached. The key is the rebuilt, sorted URL; the token is never part of it. The Worker version is part of the key by default, so a new deployment starts with an empty cache. To force fresh data, redeploy.

## Limitations
- Rate limit counters are approximate and per Cloudflare location, not a global quota.
- People behind one IP share a limit. IPv6 users can rotate addresses. Requests without a usable IP share one bucket.
- The endpoint stays public.
- **Caching is not verified.** Local `wrangler dev` (4.171.1) did not cache; check it after deploying. If it does not engage, lookups still work but every one reaches TMDb.
- `/health` only shows that the Worker runs, not that the token or bindings work.

## Commands (run in `tmdb-proxy/`)
```bat
npm test
npx wrangler@4.171.1 login
npx wrangler@4.171.1 dev
npx wrangler@4.171.1 secret put TMDB_TOKEN
npx wrangler@4.171.1 deploy
```
For local development put `TMDB_TOKEN=...` in `tmdb-proxy/.dev.vars` and never commit it. An existing production secret is kept on deploy, so `secret put` is only needed to set or change it.

Before the first deploy, check in the dashboard that the Worker is named `vexora-tmdb`, that `7001`/`7002` are unused rate limit namespaces, and note any dashboard-only settings, which the config file can overwrite.

## Production verification
1. `curl -i https://vexora-tmdb.nisalya.workers.dev/health` returns 200.
2. `curl -i "https://vexora-tmdb.nisalya.workers.dev/search/movie?query=heat"` returns 200.
3. Repeat it: `Cf-Cache-Status` should be `HIT`.
4. `.../movie/abc` returns 400, `.../person/1` returns 404, `curl -X POST .../movie/949` returns 405.
5. Send 40 searches quickly: some return 429 (the count is approximate).
6. In VEXORA, search online for a title and check the details and poster.
7. Check Workers logs contain no search text or token.

Roll back with `npx wrangler@4.171.1 rollback`.
