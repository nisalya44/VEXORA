# TMDb proxy: security (Phase 7P)

**Status:** Phase 7P.1 (Durable Object rate limiting) is tested locally only and is not deployed by this change. The Phase 7P Worker it replaces is live.

## Behaviour
- Routes: `GET /search/movie`, `/search/tv`, `/movie/{id}`, `/tv/{id}`, `/health`. Other routes get 404, other methods 405.
- Phase 7Q adds `GET /tv/{id}/season/{0-999}` (no parameters) and, on `/movie/{id}` and `/tv/{id}`, exactly `append_to_response=images` with optional `include_image_language=en,null`. Both count against the details limit and are cached for 24 hours.
- IDs are 1 to 2147483647. Search needs `query` (1-200 characters, no control characters). Optional `year` (movie) or `first_air_date_year` (TV), 1870 to current year + 10. `include_adult` is accepted and always sent as `false`. Other or repeated parameters get 400.
- Upstream is only `https://api.themoviedb.org`. Redirects are rejected, no client header is forwarded, timeout 8 s, response limit 2,000,000 bytes (header and streamed), JSON shape checked.
- Errors are `{"error":"code"}` with `no-store`. Upstream 404 stays 404, 429 stays 429, 401/403/5xx and bad responses become 502, timeouts 504.
- Logs hold only event, route kind and status. Invocation logs are off because they record URLs.
- There is no client authentication: a secret inside a desktop app is not secret.

## Required configuration (`wrangler.toml`)
- Durable Object binding `RATE_LIMITER`, class `ClientRateLimiter` (SQLite), declared under `[exports]`. Do not add `[[migrations]]`.
- Secret `RATE_LIMIT_HMAC_SECRET`: random, at least 32 characters, not equal to `TMDB_TOKEN`, never committed.
- Secret `TMDB_TOKEN`.
- Workers Caching: off for the default entrypoint (so checks and limits always run), on for `TmdbUpstream`.
- The Worker is now two files (`worker.js`, `handler.js`), so deploy with Wrangler, not the dashboard editor.

## Rate limiting
- 30 searches and 60 details per client per 60 s, counted separately, in fixed windows aligned to the clock minute. Cache hits count too. Requests that fail validation do not.
- Over the limit: 429 with `Retry-After` set to the seconds left in the window.
- **Boundary burst:** a client can send 30 searches at the end of one window and 30 at the start of the next (60 details likewise, so 120).
- The client is `CF-Connecting-IP` only. The object's name is HMAC-SHA256(IP). The IP is not stored or logged.
- Each object holds at most two counter rows and deletes them about one to two windows after its last window starts.
- Missing binding, secret or IP, and any limiter or storage error, give 503. Nothing is let through uncounted.

## Caching
Search results are cached for 5 minutes and details for 24 hours. Errors are not cached. The key is the rebuilt, sorted URL; the token is never part of it. The Worker version is part of the key by default, so a new deployment starts with an empty cache. To force fresh data, redeploy.

## Limitations
- The limit is per IP address, not per person or install. Changing the secret resets all counters.
- Workers Free has daily Durable Object limits (100,000 requests and 100,000 rows written). Past them, lookups return 503 until 00:00 UTC.
- People behind one IP share a limit. IPv6 users can rotate addresses. Requests without a usable IP get 503.
- The endpoint stays public.
- **Caching is not verified.** Local `wrangler dev` (4.171.1) did not cache; check it after deploying. If it does not engage, lookups still work but every one reaches TMDb.
- `/health` only shows that the Worker runs, not that the token or bindings work.

## Commands (run in `tmdb-proxy/`)
```bat
npm ci
npm test
npx wrangler@4.171.1 login
npx wrangler@4.171.1 dev
npx wrangler@4.171.1 deploy
```
For local development put `TMDB_TOKEN=...` and `RATE_LIMIT_HMAC_SECRET=...` in `tmdb-proxy/.dev.vars` and never commit it. Existing production secrets are kept on deploy. Leave `TMDB_TOKEN` as it is.

## Deploying Phase 7P.1
```bat
node -e "console.log(require('node:crypto').randomBytes(32).toString('hex'))"
npx wrangler@4.171.1 secret put RATE_LIMIT_HMAC_SECRET
npx wrangler@4.171.1 deploy
```
Paste the generated value at the prompt. Setting the secret first is harmless: the old code ignores it. Deploy with `wrangler deploy`; `wrangler versions upload` cannot create the Durable Object class.

## Production verification
1. `curl -i https://vexora-tmdb.nisalya.workers.dev/health` returns 200.
2. `curl -i "https://vexora-tmdb.nisalya.workers.dev/search/movie?query=heat"` returns 200.
3. Repeat it: `Cf-Cache-Status` should be `HIT`.
4. `.../movie/abc` returns 400, `.../person/1` returns 404, `curl -X POST .../movie/949` returns 405.
5. Wait for a new clock minute, then send 40 searches within it (Command Prompt):
   `for /L %i in (1,1,40) do @curl -s -o nul -w "%{http_code}\n" "https://vexora-tmdb.nisalya.workers.dev/search/movie?query=heat"`
   Expect 30 x 200, then 10 x 429. The repeats are cache hits, so this also shows hits are counted.
6. While limited, send one search from another network (for example mobile data): 200.
7. In VEXORA, search online for a movie and a TV title and check details and posters.
8. Check Workers logs contain no search text, IP or token.

**Rollback:** Cloudflare cannot roll back to a version from before the Durable Object was created, so `wrangler rollback` will not return to Phase 7P. Fix forward and redeploy. Do not simply deploy the old code: the existing namespace would be left undeclared and the deploy would be rejected.
