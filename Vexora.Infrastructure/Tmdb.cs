using System.Net.Http.Headers;
using System.Text.Json;
namespace Vexora.Infrastructure;

public sealed record OnlineMatch(int Id, bool Tv, string Title, string Date, string Overview, string? Poster,
    double Rating = 0, string Extra = "");

public sealed class TmdbException(string message) : Exception(message);

/// <summary>TMDb lookups through VEXORA's proxy (empty token), which holds the key. Fixed hosts, no redirects, bounded responses.</summary>
public sealed class TmdbClient
{
    /// <summary>Address of the deployed tmdb-proxy, ending in "/". Not a secret.</summary>
    public const string Proxy = "https://vexora-tmdb.nisalya.workers.dev/";

    private readonly HttpClient _http;
    private readonly string _token;

    public TmdbClient(string token, HttpMessageHandler? handler = null)
    {
        _token = token.Trim();
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2_000_000 };
    }

    public async Task<IReadOnlyList<OnlineMatch>> Search(string query, bool tv, int? year, CancellationToken ct = default)
    {
        // The proxy rejects control characters, queries over 200 characters and implausible years.
        query = new string(query.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (query.Length > 200) query = query[..(char.IsHighSurrogate(query[199]) ? 199 : 200)];
        if (query.Length == 0) return [];
        if (year < 1870 || year > DateTime.UtcNow.Year + 10) year = null;
        var url = $"search/{(tv ? "tv" : "movie")}?include_adult=false&query={Uri.EscapeDataString(query)}";
        if (year is { } y) url += $"&{(tv ? "first_air_date_year" : "year")}={y}";
        using var doc = await Get(url, ct);
        return doc.RootElement.TryGetProperty("results", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => Parse(e, tv)).ToList() : [];
    }

    public async Task<OnlineMatch> Details(OnlineMatch m, CancellationToken ct = default)
    {
        using var doc = await Get($"{(m.Tv ? "tv" : "movie")}/{m.Id}", ct);
        var e = doc.RootElement;
        var genres = e.TryGetProperty("genres", out var g) ? string.Join(", ", g.EnumerateArray().Select(x => Text(x, "name"))) : "";
        var length = m.Tv ? $"{Number(e, "number_of_seasons")} seasons, {Number(e, "number_of_episodes")} episodes"
                          : $"{Number(e, "runtime")} min";
        var original = Text(e, m.Tv ? "original_name" : "original_title");
        return Parse(e, m.Tv) with { Extra = $"{genres}\n{length} · {Text(e, "original_language")}\nOriginal title: {original}" };
    }

    /// <summary>Returns the cached poster path, downloading it only once. Null when unavailable.</summary>
    public async Task<string?> Poster(string? poster, string cache, CancellationToken ct = default)
    {
        if (poster is null || !System.Text.RegularExpressions.Regex.IsMatch(poster, @"^/[A-Za-z0-9_-]+\.(jpg|png)$")) return null;
        var file = Path.Combine(cache, poster[1..]);
        if (File.Exists(file)) return file;
        try
        {
            var bytes = await _http.GetByteArrayAsync("https://image.tmdb.org/t/p/w342" + poster, ct);
            Directory.CreateDirectory(cache);
            await File.WriteAllBytesAsync(file + ".tmp", bytes, ct);
            File.Move(file + ".tmp", file, true);
            return file;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    private async Task<JsonDocument> Get(string path, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, (_token.Length > 0 ? "https://api.themoviedb.org/3/" : Proxy) + path);
            if (_token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            using var response = await _http.SendAsync(request, ct);
            if ((int)response.StatusCode == 401) throw new TmdbException("Online lookup is not authorised.");
            if ((int)response.StatusCode == 429) throw new TmdbException("TMDb is busy. Try again shortly.");
            if ((int)response.StatusCode >= 500) throw new TmdbException("TMDb is temporarily unavailable. Try again later.");
            if (!response.IsSuccessStatusCode) throw new TmdbException("TMDb request failed.");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or UriFormatException or InvalidOperationException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new TmdbException("Could not reach TMDb."); }
    }

    private static OnlineMatch Parse(JsonElement e, bool tv) => new(Number(e, "id"), tv, Text(e, tv ? "name" : "title"),
        Text(e, tv ? "first_air_date" : "release_date"), Text(e, "overview"),
        Text(e, "poster_path") is { Length: > 0 } p ? p : null,
        e.TryGetProperty("vote_average", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0);

    private static string Text(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Number(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
}

/// <summary>Confirmed matches, in their own file so titles.json is never touched.</summary>
public sealed class OnlineMatchStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "tmdb-matches.json");

    public Dictionary<string, OnlineMatch> Load()
    {
        try { if (File.Exists(_path)) return new(JsonSerializer.Deserialize<Dictionary<string, OnlineMatch>>(File.ReadAllText(_path))!, StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is JsonException or IOException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    public void Set(string key, OnlineMatch? match)
    {
        var all = Load();
        if (match is null) all.Remove(key); else all[key] = match;
        Directory.CreateDirectory(directory);
        File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(all));
        File.Move(_path + ".tmp", _path, true);
    }
}
