using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

public interface ISubtitleProvider
{
    string Name { get; }
    bool IsConfigured { get; }
    Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, CancellationToken token);
    Task<byte[]> DownloadAsync(SubtitleSearchResult result, CancellationToken token);
}

/// <summary>HTTPS only, the provider's own hosts only (also after redirects), size capped, one request per second per provider.</summary>
internal sealed class ProviderHttp(HttpClient client, string domain, string apiHost)
{
    private sealed class Throttle { public readonly SemaphoreSlim Gate = new(1); public long Last = -1000; }

    // Shared by every provider object that uses the same client, so reopening the window does not reset the rate limit.
    private static readonly ConditionalWeakTable<HttpClient, ConcurrentDictionary<string, Throttle>> Throttles = new();
    private readonly Throttle _throttle = Throttles.GetOrCreateValue(client).GetOrAdd(domain, _ => new Throttle());

    private bool Allowed(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    public async Task<byte[]> SendAsync(HttpMethod method, Uri uri, Action<HttpRequestMessage> authorize, CancellationToken token, string? json = null)
    {
        await _throttle.Gate.WaitAsync(token);
        try
        {
            var wait = _throttle.Last + 1000 - Environment.TickCount64;
            if (wait > 0) await Task.Delay((int)wait, token);
            for (int hop = 0; hop < 4; hop++)
            {
                if (!Allowed(uri))
                    throw new SubtitleException("Blocked an address outside " + domain + ".");
                using var message = new HttpRequestMessage(method, uri);
                message.Headers.TryAddWithoutValidation("User-Agent", "VEXORA v1.0");
                message.Headers.TryAddWithoutValidation("Accept", "application/json");
                if (uri.Host == apiHost) authorize(message);          // keys go to the API host and nowhere else
                if (json != null) message.Content = new StringContent(json, Encoding.UTF8, "application/json");
                _throttle.Last = Environment.TickCount64;
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
                // A client that follows redirects by itself would skip the checks above, so its answer is refused.
                if (response.RequestMessage?.RequestUri is { } final && final != uri)
                    throw new SubtitleException("Blocked an unchecked redirect.");
                int code = (int)response.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
                {
                    uri = new Uri(uri, next);
                    if (code is 301 or 302 or 303) { method = HttpMethod.Get; json = null; }
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new SubtitleException(response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The API key was refused.",
                        HttpStatusCode.TooManyRequests => "Rate limit or daily quota reached. Try later.",
                        HttpStatusCode.NotAcceptable => "Download quota reached.",
                        _ => "Server error (HTTP " + code + ")."
                    });
                if (response.Content.Headers.ContentLength > SubtitleValidator.MaxDownload) throw new SubtitleException("The response is too large.");
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var copy = new MemoryStream();
                var buffer = new byte[81920]; int n;
                while ((n = await stream.ReadAsync(buffer, token)) > 0)
                {
                    if (copy.Length + n > SubtitleValidator.MaxDownload) throw new SubtitleException("The response is too large.");
                    copy.Write(buffer, 0, n);
                }
                return copy.ToArray();
            }
            throw new SubtitleException("Too many redirects.");
        }
        finally { _throttle.Gate.Release(); }
    }
}

public static class SubtitleHttp
{
    /// <summary>The client the providers need: no automatic redirects (each hop is checked here) and no cookies.</summary>
    public static HttpClient CreateClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(40) };

    /// <summary>A key that is safe to put in a header. The message never contains the key.</summary>
    internal static string HeaderKey(string? key)
    {
        var value = key?.Trim() ?? "";
        return value.Length > 0 && value.All(c => c is > ' ' and <= '~') ? value
            : throw new SubtitleException("The saved API key is not valid. Enter it again.");
    }
}

internal static class Json
{
    public static JsonElement? Get(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    public static string? Str(this JsonElement e, string name) => e.Get(name) is { } v
        ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null : null;
    public static double? Num(this JsonElement e, string name) =>
        double.TryParse(e.Str(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    public static int? Int(this JsonElement e, string name) => e.Num(name) is { } d && d > 0 ? (int)d : null;
    public static bool? Bool(this JsonElement e, string name) => e.Get(name) is { } v
        ? v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetRawText() != "0") : null;
    public static IEnumerable<JsonElement> Items(this JsonElement e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();
}

public sealed class OpenSubtitlesProvider(HttpClient client, Func<string?> apiKey) : ISubtitleProvider
{
    private const string Base = "https://api.opensubtitles.com/api/v1/";
    private readonly ProviderHttp _http = new(client, "opensubtitles.com", "api.opensubtitles.com");
    public string Name => "OpenSubtitles";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(apiKey());
    private void Authorize(HttpRequestMessage m) => m.Headers.TryAddWithoutValidation("Api-Key", SubtitleHttp.HeaderKey(apiKey()));

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, CancellationToken token)
    {
        var r = request.Release;
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)   // the API prefers sorted, lower-case parameters
        {
            ["languages"] = request.Language,
            ["query"] = Path.GetFileNameWithoutExtension(request.FileName).ToLowerInvariant()
        };
        if (request.MovieHash != null) query["moviehash"] = request.MovieHash;
        if (r.Season != null && r.Episode != null) { query["season_number"] = r.Season.ToString()!; query["episode_number"] = r.Episode.ToString()!; }
        var list = await Query(query, token);
        // A full file name can be too specific for the text search: fall back to title (and year).
        if (list.Count == 0 && r.Title.Length > 0)
        {
            query["query"] = r.Title;
            if (r.Year != null && r.Episode == null) query["year"] = r.Year.ToString()!;
            list = await Query(query, token);
        }
        return list;
    }

    private async Task<List<SubtitleSearchResult>> Query(SortedDictionary<string, string> query, CancellationToken token)
    {
        var url = Base + "subtitles?" + string.Join("&", query.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
        using var doc = JsonDocument.Parse(await _http.SendAsync(HttpMethod.Get, new Uri(url), Authorize, token));
        var list = new List<SubtitleSearchResult>();
        foreach (var item in doc.RootElement.Items("data"))
        {
            if (item.Get("attributes") is not { } a) continue;
            var file = a.Items("files").FirstOrDefault();
            if (file.ValueKind != JsonValueKind.Object || file.Str("file_id") is not { } id) continue;
            var feature = a.Get("feature_details") ?? default;
            bool episode = feature.Str("feature_type")?.Equals("Episode", StringComparison.OrdinalIgnoreCase) == true;
            list.Add(new SubtitleSearchResult
            {
                Provider = Name, DownloadKey = id,
                ReleaseName = a.Str("release") ?? file.Str("file_name") ?? "",
                Language = SubtitleLanguages.Normalize(a.Str("language")),
                HashMatch = a.Bool("moviehash_match") == true,
                HearingImpaired = a.Bool("hearing_impaired"), Fps = a.Num("fps"),
                Title = episode ? feature.Str("parent_title") : feature.Str("title"), Year = episode ? null : feature.Int("year"),
                Season = episode ? feature.Int("season_number") : null, Episode = episode ? feature.Int("episode_number") : null,
                Downloads = (long)(a.Num("download_count") ?? 0), Trusted = a.Bool("from_trusted") == true,
                MachineTranslated = a.Bool("ai_translated") == true || a.Bool("machine_translated") == true
            });
        }
        return list;
    }

    public async Task<byte[]> DownloadAsync(SubtitleSearchResult result, CancellationToken token)
    {
        if (!long.TryParse(result.DownloadKey, out var id)) throw new SubtitleException("Bad file id.");
        var body = await _http.SendAsync(HttpMethod.Post, new Uri(Base + "download"), Authorize, token, "{\"file_id\":" + id + "}");
        using var doc = JsonDocument.Parse(body);
        if (!Uri.TryCreate(doc.RootElement.Str("link"), UriKind.Absolute, out var link))
            throw new SubtitleException("OpenSubtitles gave no download link (quota may be used up).");
        return await _http.SendAsync(HttpMethod.Get, link, Authorize, token);
    }
}

public sealed class SubdlProvider(HttpClient client, Func<string?> apiKey, bool shared = false) : ISubtitleProvider
{
    private readonly ProviderHttp _http = new(client, "subdl.com", "api.subdl.com");
    public string Name => "SubDL";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(apiKey());
    private void Authorize(HttpRequestMessage m) => m.Headers.TryAddWithoutValidation("Authorization", "Bearer " + SubtitleHttp.HeaderKey(apiKey()));

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, CancellationToken token)
    {
        if (shared) return await SearchSharedAsync(request, token);
        var url = "https://api.subdl.com/api/v2/files/search?filename=" + Uri.EscapeDataString(request.FileName)
            + "&languages=" + request.Language.ToUpperInvariant() + "&episode_scope=exact&subs_per_page=30"
            + "&type=" + (request.Release.Episode != null ? "tv" : "movie");
        using var doc = JsonDocument.Parse(await _http.SendAsync(HttpMethod.Get, new Uri(url), Authorize, token));
        var root = doc.RootElement;
        if (root.Bool("status") == false) return Array.Empty<SubtitleSearchResult>();
        var match = root.Get("match") ?? default;
        var list = new List<SubtitleSearchResult>();
        foreach (var s in root.Items("subtitles"))
        {
            var link = s.Str("url"); var release = s.Str("release_name");
            if (string.IsNullOrWhiteSpace(link) || string.IsNullOrWhiteSpace(release)) continue;
            list.Add(new SubtitleSearchResult
            {
                Provider = Name, DownloadKey = link, ReleaseName = release,
                Language = SubtitleLanguages.Normalize(s.Str("lang") ?? s.Str("language")),
                ProviderScore = s.Num("match_score"), HearingImpaired = s.Bool("hi"), Fps = s.Num("fps"),
                Title = match.Str("title"), Year = match.Int("year"),
                Season = s.Int("season") ?? match.Int("season"), Episode = s.Int("episode") ?? match.Int("episode")
            });
        }
        return list;
    }

    /// <summary>
    /// For the key built into VEXORA: the v1 search, whose files download from dl.subdl.com without the key, so each user has
    /// their own daily download limit and only searches count against the shared key.
    /// </summary>
    private async Task<IReadOnlyList<SubtitleSearchResult>> SearchSharedAsync(SubtitleSearchRequest request, CancellationToken token)
    {
        var r = request.Release;
        if (r.Title.Length == 0) return Array.Empty<SubtitleSearchResult>();
        var url = "https://api.subdl.com/api/v1/subtitles?api_key=" + Uri.EscapeDataString(SubtitleHttp.HeaderKey(apiKey()))
            + "&film_name=" + Uri.EscapeDataString(r.Title) + "&languages=" + request.Language.ToUpperInvariant()
            + "&subs_per_page=30&releases=1&type=" + (r.Episode != null ? "tv" : "movie");
        if (r.Season != null && r.Episode != null) url += $"&season_number={r.Season}&episode_number={r.Episode}";
        else if (r.Year != null) url += "&year=" + r.Year;
        using var doc = JsonDocument.Parse(await _http.SendAsync(HttpMethod.Get, new Uri(url), _ => { }, token));
        var root = doc.RootElement;
        var list = new List<SubtitleSearchResult>();
        if (root.Bool("status") == false) return list;
        var match = root.Items("results").FirstOrDefault();
        foreach (var s in root.Items("subtitles"))
        {
            var link = s.Str("url")?.Split('?')[0];       // never carry a key into the download address
            var release = s.Str("release_name") ?? s.Str("name");
            if (link == null || !link.StartsWith("/subtitle/") || string.IsNullOrWhiteSpace(release)) continue;
            list.Add(new SubtitleSearchResult
            {
                Provider = Name, DownloadKey = link, ReleaseName = release,
                Language = SubtitleLanguages.Normalize(s.Str("lang") ?? s.Str("language")),
                HearingImpaired = s.Bool("hi"), Fps = s.Num("fps"),
                Title = match.Str("name"), Year = r.Episode == null ? match.Int("year") : null,
                Season = s.Int("season"), Episode = s.Int("episode")
            });
        }
        return list;
    }

    /// <summary>SubDL's page does not document the shape of "url", so both full and relative forms are accepted, on subdl.com only.</summary>
    internal static Uri Resolve(string link) =>
        link.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? new Uri(link)
        : link.StartsWith("//") || link.Contains("://") ? throw new SubtitleException("Unsupported download address.")
        : link.StartsWith("/api/") ? new Uri("https://api.subdl.com" + link)
        : new Uri("https://dl.subdl.com/" + (link.TrimStart('/').StartsWith("subtitle/") ? "" : "subtitle/") + link.TrimStart('/'));

    public Task<byte[]> DownloadAsync(SubtitleSearchResult result, CancellationToken token) =>
        _http.SendAsync(HttpMethod.Get, Resolve(result.DownloadKey), shared ? _ => { } : Authorize, token);
}

/// <summary>Needs no key or account. Uses Podnapisi's JSON search, the same one open-source subtitle tools use.</summary>
public sealed class PodnapisiProvider(HttpClient client) : ISubtitleProvider
{
    private const string Base = "https://www.podnapisi.net/subtitles/";
    private readonly ProviderHttp _http = new(client, "podnapisi.net", "www.podnapisi.net");
    public string Name => "Podnapisi";
    public bool IsConfigured => true;

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, CancellationToken token)
    {
        var r = request.Release;
        if (r.Title.Length == 0) return Array.Empty<SubtitleSearchResult>();
        var url = Base + "search/advanced?keywords=" + Uri.EscapeDataString(r.Title) + "&language=" + request.Language;
        url += r.Season != null && r.Episode != null
            ? $"&seasons={r.Season}&episodes={r.Episode}&movie_type=tv-series&movie_type=mini-series"
            : "&movie_type=movie" + (r.Year != null ? "&year=" + r.Year : "");
        using var doc = JsonDocument.Parse(await _http.SendAsync(HttpMethod.Get, new Uri(url), _ => { }, token));
        var list = new List<SubtitleSearchResult>();
        foreach (var s in doc.RootElement.Items("data"))
        {
            if (s.Str("id") is not { } id || s.Get("movie") is not { } movie) continue;
            var episode = movie.Get("episode_info") ?? default;
            var item = new SubtitleSearchResult
            {
                Provider = Name, DownloadKey = id, ReleaseName = $"{movie.Str("title")} {movie.Int("year")}".Trim(),
                Language = SubtitleLanguages.Normalize(s.Str("language")),
                Title = movie.Str("title"), Year = r.Episode == null ? movie.Int("year") : null,
                Season = episode.Int("season"), Episode = episode.Int("episode"), Fps = s.Num("fps"),
                HearingImpaired = s.Items("flags").Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "hearing_impaired")
            };
            // One subtitle can list several releases: show the one closest to this video.
            var best = s.Items("releases").Concat(s.Items("custom_releases"))
                .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                .Select(x => SubtitleMatchEvaluator.Evaluate(request, item with { ReleaseName = x.GetString()! }))
                .OrderByDescending(x => x.Level).ThenByDescending(x => x.Points).FirstOrDefault();
            list.Add(best == null ? item : item with { ReleaseName = best.ReleaseName });
        }
        return list;
    }

    public Task<byte[]> DownloadAsync(SubtitleSearchResult result, CancellationToken token)
    {
        if (result.DownloadKey.Length == 0 || !result.DownloadKey.All(char.IsAsciiLetterOrDigit)) throw new SubtitleException("Bad subtitle id.");
        return _http.SendAsync(HttpMethod.Get, new Uri(Base + result.DownloadKey + "/download?container=zip"), _ => { }, token);
    }
}

/// <summary>Addic7ed subtitles through the Gestdown API: TV episodes only, no key or account.</summary>
public sealed class Addic7edProvider(HttpClient client) : ISubtitleProvider
{
    private const string Base = "https://api.gestdown.info";
    private readonly ProviderHttp _http = new(client, "gestdown.info", "api.gestdown.info");
    private static readonly Dictionary<string, string> Codes = new()
    {
        ["en"] = "eng", ["ar"] = "ara", ["zh"] = "zho", ["nl"] = "nld", ["fr"] = "fra", ["de"] = "deu", ["id"] = "ind", ["it"] = "ita",
        ["ja"] = "jpn", ["ko"] = "kor", ["pt"] = "por", ["ru"] = "rus", ["es"] = "spa", ["th"] = "tha", ["tr"] = "tur"
    };
    public string Name => "Addic7ed";
    public bool IsConfigured => true;

    private static string Clean(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private async Task<JsonDocument?> Get(string path, CancellationToken token)
    {
        try { return JsonDocument.Parse(await _http.SendAsync(HttpMethod.Get, new Uri(Base + path), _ => { }, token)); }
        catch (SubtitleException ex) when (ex.Message.Contains("404")) { return null; }     // unknown show or episode
    }

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, CancellationToken token)
    {
        var r = request.Release;
        var list = new List<SubtitleSearchResult>();
        if (r.Season is not { } season || r.Episode is not { } number || r.Title.Length == 0 || !Codes.TryGetValue(request.Language, out var code)) return list;

        using var shows = await Get("/shows/search/" + Uri.EscapeDataString(r.Title), token);
        var id = shows?.RootElement.Items("shows").FirstOrDefault(s => Clean(s.Str("name") ?? "") == Clean(r.Title)) is { ValueKind: JsonValueKind.Object } show ? show.Str("id") : null;
        if (id == null) return list;

        using var doc = await Get($"/subtitles/get/{Uri.EscapeDataString(id)}/{season}/{number}/{code}", token);
        if (doc == null) return list;
        foreach (var s in doc.RootElement.Items("matchingSubtitles"))
        {
            var link = s.Str("downloadUri"); var version = s.Str("version") ?? "";
            if (link == null || !link.StartsWith("/subtitles/download/") || s.Bool("completed") == false) continue;
            list.Add(new SubtitleSearchResult
            {
                Provider = Name, DownloadKey = link, ReleaseName = $"{r.Title.Replace(' ', '.')}.S{season:00}E{number:00}.{version}".TrimEnd('.'),
                Language = request.Language, Title = r.Title, Season = season, Episode = number, PartialName = true,
                HearingImpaired = s.Bool("hearingImpaired"), Downloads = (long)(s.Num("downloadCount") ?? 0)
            });
        }
        return list;
    }

    public Task<byte[]> DownloadAsync(SubtitleSearchResult result, CancellationToken token) =>
        _http.SendAsync(HttpMethod.Get, new Uri(Base + result.DownloadKey), _ => { }, token);
}

public sealed record ProviderStatus(string Provider, string Text);

public sealed class SubtitleProviderManager(IReadOnlyList<ISubtitleProvider> providers, TimeSpan? timeout = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(25);
    public IReadOnlyList<ISubtitleProvider> Providers => providers;

    /// <summary>Searches all providers at once. One failing never stops the others; <paramref name="update"/> gets the ranked list so far.</summary>
    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(SubtitleSearchRequest request, Action<ProviderStatus, IReadOnlyList<SubtitleSearchResult>>? update, CancellationToken token)
    {
        var all = new List<SubtitleSearchResult>();
        async Task One(ISubtitleProvider p)
        {
            string text;
            if (!p.IsConfigured) return;          // users are never asked for a key: an unavailable provider is simply left out
            else
            {
                update?.Invoke(new(p.Name, "searching..."), SubtitleMatchEvaluator.Rank(request, Snapshot()));
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(_timeout);
                try
                {
                    var found = await p.SearchAsync(request, limit.Token);
                    lock (all) all.AddRange(found);
                    text = $"{SubtitleMatchEvaluator.Rank(request, found).Count} usable result(s)";
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { text = "timed out"; }
                catch (OperationCanceledException) { throw; }
                catch (HttpRequestException) { text = "could not connect (are you offline?)"; }
                catch (SubtitleException ex) { text = ex.Message; }
                catch (Exception) { text = "unexpected response"; }
            }
            update?.Invoke(new(p.Name, text), SubtitleMatchEvaluator.Rank(request, Snapshot()));
        }
        List<SubtitleSearchResult> Snapshot() { lock (all) return all.ToList(); }
        await Task.WhenAll(providers.Select(One));
        return SubtitleMatchEvaluator.Rank(request, Snapshot());
    }

    public async Task<SubtitleFile> DownloadAsync(SubtitleSearchResult result, SubtitleSearchRequest request, CancellationToken token)
    {
        var provider = providers.First(p => p.Name == result.Provider);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_timeout);
        try { return SubtitleValidator.Extract(await provider.DownloadAsync(result, limit.Token), request.Release); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new SubtitleException("The download timed out."); }
        catch (HttpRequestException) { throw new SubtitleException("Could not connect (are you offline?)."); }
        catch (JsonException) { throw new SubtitleException("The provider sent an unexpected response."); }
        // Anything else is replaced too: a raw message could carry an address or a header value.
        catch (Exception ex) when (ex is not SubtitleException and not OperationCanceledException) { throw new SubtitleException("The download failed."); }
    }
}

/// <summary>API keys encrypted for the current Windows user (DPAPI), in their own file: never in settings.json or preference backups.</summary>
public sealed class SubtitleKeyStore(string directory, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
{
    private readonly string _path = Path.Combine(directory, "subtitle-keys.dat");
    private readonly Func<byte[], byte[]> _protect = protect ?? (b => Dpapi.Run(b, true));
    private readonly Func<byte[], byte[]> _unprotect = unprotect ?? (b => Dpapi.Run(b, false));

    public string? Get(string provider) => Load().GetValueOrDefault(provider);

    public void Set(string provider, string? key)
    {
        var all = Load();
        if (string.IsNullOrWhiteSpace(key)) all.Remove(provider); else all[provider] = key.Trim();
        Directory.CreateDirectory(directory);
        var temp = _path + ".tmp";
        File.WriteAllBytes(temp, _protect(JsonSerializer.SerializeToUtf8Bytes(all)));
        File.Move(temp, _path, true);
    }

    private Dictionary<string, string> Load()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(_unprotect(File.ReadAllBytes(_path))) ?? new() : new(); }
        catch { return new(); }          // damaged, or written by another Windows user: ask for the keys again
    }
}
