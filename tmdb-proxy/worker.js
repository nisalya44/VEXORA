// Holds the TMDb token server-side. Only the four lookups VEXORA needs are forwarded.
export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const allowed = /^\/(search\/(movie|tv)|(movie|tv)\/\d{1,9})$/;
    if (request.method !== "GET" || !allowed.test(url.pathname)) return new Response("Not found", { status: 404 });
    const target = new URL("https://api.themoviedb.org/3" + url.pathname);
    for (const name of ["query", "year", "first_air_date_year"]) {
      const value = url.searchParams.get(name);
      if (value) target.searchParams.set(name, value.slice(0, 200));
    }
    target.searchParams.set("include_adult", "false");
    const reply = await fetch(target, {
      headers: { Authorization: `Bearer ${env.TMDB_TOKEN}`, Accept: "application/json" },
      cf: { cacheTtl: 86400, cacheEverything: true },
    });
    return new Response(reply.body, { status: reply.status, headers: { "Content-Type": "application/json" } });
  },
};
