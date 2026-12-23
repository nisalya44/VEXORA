using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vexora.Infrastructure;

public sealed record OnlineMatch(int Id, bool Tv, string Title, string Date, string Overview, string? Poster,
    double Rating = 0, string Extra = "")
{
    public string OriginalTitle { get; init; } = "";
    public string Genres { get; init; } = "";
    public string Language { get; init; } = "";
    public string EndDate { get; init; } = "";
    public int Runtime { get; init; }
    public int Votes { get; init; }
    public int Seasons { get; init; }
    public int Episodes { get; init; }
    public string? Backdrop { get; init; }
    public bool PosterChosen { get; init; }
    public bool BackdropChosen { get; init; }
    public string? Identity { get; init; }

    /// <summary>Applies a re-fetched record. Selected images stay, unless new artwork was asked for and the user never chose one.</summary>
    public OnlineMatch Refreshed(OnlineMatch fresh, bool newArtwork) => fresh with
    {
        Identity = Identity, PosterChosen = PosterChosen, BackdropChosen = BackdropChosen,
        Poster = newArtwork && !PosterChosen ? fresh.Poster ?? Poster : Poster ?? fresh.Poster,
        Backdrop = newArtwork && !BackdropChosen ? fresh.Backdrop ?? Backdrop : Backdrop ?? fresh.Backdrop,
    };
}

public sealed record ArtworkOptions(List<string> Posters, List<string> Backdrops, Dictionary<int, string> SeasonPosters);

public sealed record EpisodeInfo(int Number, string Name, string Overview, string AirDate, int Runtime, double Rating, string? Still);

public sealed record SeasonInfo(int Number, string Name, string Overview, string AirDate, string? Poster, List<EpisodeInfo> Episodes)
{
    /// <summary>The record for a local episode number, or null. Nothing is guessed.</summary>
    public EpisodeInfo? Episode(int number) => Episodes.FirstOrDefault(e => e.Number == number);
}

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

    /// <summary>Full record and image choices for a known TMDb id, in one request.</summary>
    public async Task<(OnlineMatch Match, ArtworkOptions Art)> Details(OnlineMatch m, CancellationToken ct = default)
    {
        using var doc = await Get($"{(m.Tv ? "tv" : "movie")}/{m.Id}?append_to_response=images&include_image_language=en,null", ct);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object || Number(e, "id") != m.Id) throw new TmdbException("TMDb sent an unexpected reply.");
        var genres = string.Join(", ", Items(e, "genres").Select(x => Text(x, "name")));
        var length = m.Tv ? $"{Number(e, "number_of_seasons")} seasons, {Number(e, "number_of_episodes")} episodes"
                          : $"{Number(e, "runtime")} min";
        var original = Text(e, m.Tv ? "original_name" : "original_title");
        var language = Text(e, "original_language");
        var match = Parse(e, m.Tv) with
        {
            Extra = $"{genres}\n{length} · {language}\nOriginal title: {original}",
            OriginalTitle = original, Genres = genres, Language = language, Votes = Number(e, "vote_count"),
            Runtime = Number(e, "runtime"), EndDate = Text(e, "last_air_date"),
            Seasons = Number(e, "number_of_seasons"), Episodes = Number(e, "number_of_episodes"),
            Backdrop = ImagePath(e, "backdrop_path"),
        };
        var images = e.TryGetProperty("images", out var i) ? i : default;
        List<string> Paths(string name, string? first) => new[] { first }
            .Concat(Items(images, name).Select(x => ImagePath(x, "file_path"))).OfType<string>().Distinct().Take(20).ToList();
        var seasons = new Dictionary<int, string>();
        foreach (var x in Items(e, "seasons"))
            if (ImagePath(x, "poster_path") is { } p) seasons[Number(x, "season_number")] = p;
        return (match, new ArtworkOptions(Paths("posters", match.Poster), Paths("backdrops", match.Backdrop), seasons));
    }

    public async Task<SeasonInfo> Season(int series, int number, CancellationToken ct = default)
    {
        using var doc = await Get($"tv/{series}/season/{number}", ct);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("episodes", out var list) || list.ValueKind != JsonValueKind.Array
            || !e.TryGetProperty("season_number", out var n) || !n.TryGetInt32(out var found) || found != number)
            throw new TmdbException("TMDb sent an unexpected reply.");
        var episodes = list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => new EpisodeInfo(
            Number(x, "episode_number"), Text(x, "name"), Text(x, "overview"), Text(x, "air_date"), Number(x, "runtime"),
            Real(x, "vote_average"), ImagePath(x, "still_path"))).ToList();
        return new(number, Text(e, "name"), Text(e, "overview"), Text(e, "air_date"), ImagePath(e, "poster_path"), episodes);
    }

    public const int MaxImageBytes = 5_000_000;
    private static readonly string[] Sizes = ["w185", "w300", "w342", "w780", "w1280"];

    public static bool IsImagePath(string? path) => path is not null && Regex.IsMatch(path, @"^/[A-Za-z0-9_-]+\.(jpg|png)\z");

    /// <summary>Where an image is cached, or null for a path or size that is not allowed. w342 posters keep their old place.</summary>
    public static string? ImageFile(string? path, string size, string cache) => !IsImagePath(path) || !Sizes.Contains(size) ? null
        : size == "w342" ? Path.Combine(cache, path![1..]) : Path.Combine(cache, size, path![1..]);

    public Task<string?> Poster(string? poster, string cache, CancellationToken ct = default) => Image(poster, "w342", cache, false, ct);

    /// <summary>Downloads once, unless refreshing. A failed refresh keeps the old file. Null when unavailable.</summary>
    public async Task<string?> Image(string? path, string size, string cache, bool refresh = false, CancellationToken ct = default)
    {
        if (ImageFile(path, size, cache) is not { } file) return null;
        var existing = File.Exists(file) ? file : null;
        if (existing is not null && !refresh) return existing;
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await _http.GetAsync($"https://image.tmdb.org/t/p/{size}{path}", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes) return existing;
            using var body = await response.Content.ReadAsStreamAsync(limit.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, limit.Token)) > 0)
            {
                if (bytes.Length + read > MaxImageBytes) return existing;
                bytes.Write(buffer, 0, read);
            }
            var data = bytes.ToArray();
            // Check the content itself: only real JPEG or PNG data is cached.
            if (!(data.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) || data.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })))
                return existing;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(temp, data, limit.Token);
            File.Move(temp, file, true);
            return file;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            || ex is OperationCanceledException && !ct.IsCancellationRequested) { return existing; }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<JsonDocument> Get(string path, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, (_token.Length > 0 ? "https://api.themoviedb.org/3/" : Proxy) + path);
            if (_token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            using var response = await _http.SendAsync(request, ct);
            if ((int)response.StatusCode == 401) throw new TmdbException("Online lookup is not authorised.");
            if ((int)response.StatusCode == 404) throw new TmdbException("TMDb has no record for this.");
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
        Text(e, tv ? "first_air_date" : "release_date"), Text(e, "overview"), ImagePath(e, "poster_path"), Real(e, "vote_average"));

    private static IEnumerable<JsonElement> Items(JsonElement e, string n) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];
    private static string? ImagePath(JsonElement e, string n) => Text(e, n) is var p && IsImagePath(p) ? p : null;
    private static string Text(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Number(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
    private static double Real(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
