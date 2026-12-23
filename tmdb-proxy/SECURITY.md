# TMDb proxy: security review (Phase 7O)

Code review of `worker.js` only. The deployed Worker was not probed.

## In place
- Paths: anchored allow-list (`/search/movie`, `/search/tv`, `/movie/{id}`, `/tv/{id}`).
- Method: GET only; anything else gets 404.
- Query: only `query`, `year`, `first_air_date_year` are forwarded, cut to 200 characters; `include_adult=false` is forced.
- The token stays in the `TMDB_TOKEN` secret.
- The app does not follow redirects and caps responses at 2,000,000 bytes.

## Limitations
- **No rate limiting.** Anyone who knows the address can use the proxy and your TMDb quota.
- No client authentication. A key shipped in a public app would not stay secret.
- The Worker follows upstream redirects (the `fetch` default).
- The Worker does not cap response size.
- `year` values are not checked to be numbers.
- A failed upstream fetch is not caught, so Cloudflare returns its own error page.
- No response caching, so repeated searches reach TMDb every time.

## Recommended rate limit (not applied, not tested)
Use the Workers Rate Limiting binding (Wrangler 4.36.0 or later). In the Wrangler config:

```toml
[[ratelimits]]
name = "TMDB_LIMITER"
namespace_id = "1001"   # unique within your account

  [ratelimits.simple]
  limit = 60
  period = 60           # only 10 or 60
```

At the start of `fetch` in `worker.js`:

```js
const { success } = await env.TMDB_LIMITER.limit({ key: request.headers.get("CF-Connecting-IP") ?? "unknown" });
if (!success) return new Response("Too many requests", { status: 429 });
```

The app already shows "TMDb is busy" for a 429. One match uses two requests (search, then details).

- Limits are approximate and counted per Cloudflare location, so this is not a global cap.
- People behind one IP address share a limit.
- The repository has no Wrangler config file, so check the Worker name and settings before deploying one.
- Test with `npx wrangler dev` before `npx wrangler deploy`.

Reference: https://developers.cloudflare.com/workers/runtime-apis/bindings/rate-limit/
