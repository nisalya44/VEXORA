using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Small JSON files written atomically, with the previous good copy kept as .bak.</summary>
public static class SafeJson
{
    public static T? Load<T>(string file) where T : class
    {
        foreach (var candidate in new[] { file, file + ".bak" })
        {
            try { if (File.Exists(candidate) && JsonSerializer.Deserialize<T>(File.ReadAllText(candidate)) is { } data) return data; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public static void Save<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value));
        if (File.Exists(file))
        {
            // A damaged primary is set aside and never replaces a good backup.
            try { using var _ = JsonDocument.Parse(File.ReadAllText(file)); File.Copy(file, file + ".bak", true); }
            catch (JsonException) { File.Copy(file, file + ".corrupt", true); }
        }
        File.Move(temp, file, true);
    }
}

/// <summary>Confirmed matches, in their own file so titles.json is never touched.
/// The file stays a flat key/match map, so older VEXORA versions can still read it.</summary>
public sealed class OnlineMatchStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "tmdb-matches.json");

    public static string Key(ParsedTitle t) => t.Kind == TitleKind.Episode ? "tv:" + t.Title : t.Path;

    public Dictionary<string, OnlineMatch> Load()
    {
        var all = new Dictionary<string, OnlineMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in SafeJson.Load<Dictionary<string, OnlineMatch>>(_path) ?? [])
            if (pair.Value is not null) all[pair.Key] = pair.Value;
        return all;
    }

    public void Set(string key, OnlineMatch? match)
    {
        var all = Load();
        if (match is null) all.Remove(key); else all[key] = match;
        SafeJson.Save(_path, all);
    }

    /// <summary>The match for a title. A renamed movie is found by identity, unless that would be ambiguous. Never writes.</summary>
    public OnlineMatch? Find(ParsedTitle t)
    {
        var all = Load();
        if (all.TryGetValue(Key(t), out var exact)) return exact;
        var same = SameMovie(all, t);
        return same.Select(p => p.Value.Id).Distinct().Count() == 1 ? same[0].Value : null;
    }

    public void Save(ParsedTitle t, OnlineMatch match) =>
        Set(Key(t), t.Kind == TitleKind.Movie ? match with { Identity = MediaIdentity.Movie(t.Title, t.Year) } : match);

    /// <summary>Also removes older entries of the same movie, or a rename lookup would bring the match back.</summary>
    public void Clear(ParsedTitle t)
    {
        var current = Find(t);
        var all = Load();
        all.Remove(Key(t));
        if (current is not null)
            foreach (var pair in SameMovie(all, t).Where(p => p.Value.Id == current.Id)) all.Remove(pair.Key);
        SafeJson.Save(_path, all);
    }

    private static List<KeyValuePair<string, OnlineMatch>> SameMovie(Dictionary<string, OnlineMatch> all, ParsedTitle t)
    {
        if (t.Kind != TitleKind.Movie || MediaIdentity.Movie(t.Title, t.Year) is not { } id) return [];
        return all.Where(p => !p.Value.Tv && !p.Key.StartsWith("tv:", StringComparison.Ordinal) && Identities(p.Key, p.Value).Contains(id)).ToList();
    }

    // Entries saved before this version have no Identity: derive it from the old file name or the TMDb title.
    private static IEnumerable<string?> Identities(string path, OnlineMatch m)
    {
        yield return m.Identity;
        var old = MediaTitleParser.Parse(path);
        if (old.Kind == TitleKind.Movie) yield return MediaIdentity.Movie(old.Title, old.Year);
        if (m.Date.Length >= 4 && int.TryParse(m.Date[..4], out var year)) yield return MediaIdentity.Movie(m.Title, year);
    }
}

/// <summary>Artwork choices and season details, one small file each, so matches are not rewritten for them.</summary>
public sealed class TmdbCache(string directory)
{
    private string File_(string name) => Path.Combine(directory, "tmdb-cache", name + ".json");
    public ArtworkOptions? Artwork(bool tv, int id) => SafeJson.Load<ArtworkOptions>(File_($"art-{(tv ? "tv" : "movie")}-{id}"));
    public void SaveArtwork(bool tv, int id, ArtworkOptions art) => SafeJson.Save(File_($"art-{(tv ? "tv" : "movie")}-{id}"), art);
    public SeasonInfo? Season(int id, int number) => SafeJson.Load<SeasonInfo>(File_($"season-{id}-{number}"));
    public void SaveSeason(int id, SeasonInfo season) => SafeJson.Save(File_($"season-{id}-{season.Number}"), season);
}
