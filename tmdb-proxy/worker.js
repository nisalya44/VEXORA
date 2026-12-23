// Holds the TMDb token server-side. Only the four lookups VEXORA needs are forwarded.
// The default entrypoint (never cached) checks every request; TmdbUpstream sits behind Workers Caching.
import { WorkerEntrypoint } from "cloudflare:workers";
import { gateway, upstream } from "./handler.js";

export { ClientRateLimiter } from "./limiter.js";

export class TmdbUpstream extends WorkerEntrypoint {
  fetch(request) {
    const url = new URL(request.url);
    return upstream(url.pathname + url.search, this.env);
  }
}

export default {
  fetch(request, env, ctx) {
    return gateway(request, env, (path) => ctx.exports.TmdbUpstream.fetch(new Request("https://tmdb.internal" + path)));
  },
};
