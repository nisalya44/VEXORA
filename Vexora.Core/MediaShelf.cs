namespace Vexora.Core;

/// <summary>User decisions, stored apart from parsed facts so a rescan cannot erase them.</summary>
public class TitleRecord
{
    public ParsedTitle? Correction { get; set; }
    public bool Watched { get; set; }
    public DateTime? WatchedAt { get; set; }
}

public record SeriesShelf(string Name, IReadOnlyList<ParsedTitle> Episodes)
{
    public IEnumerable<IGrouping<int, ParsedTitle>> Seasons => Episodes.GroupBy(e => e.Season);
}

public static class MediaShelf
{
    public static ParsedTitle Resolve(string path, IReadOnlyDictionary<string, TitleRecord> records) =>
        records.TryGetValue(path, out var r) && r.Correction is { } c
            ? c with { Path = path } : MediaTitleParser.Parse(path);

    public static IReadOnlyList<SeriesShelf> Series(IEnumerable<ParsedTitle> titles) =>
        titles.Where(t => t.Kind == TitleKind.Episode)
            .GroupBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SeriesShelf(g.Key, g.OrderBy(e => e.Season)
                .ThenBy(e => e.Episodes?.FirstOrDefault() ?? 0).ThenBy(e => e.Path).ToList()))
            .ToList();

    /// <summary>First unwatched regular episode. A watched edition counts for all its copies.</summary>
    public static ParsedTitle? NextUnwatched(SeriesShelf series, IReadOnlyDictionary<string, TitleRecord> records)
    {
        var seen = series.Episodes.Where(e => records.TryGetValue(e.Path, out var r) && r.Watched)
            .SelectMany(e => (e.Episodes ?? []).Select(n => (e.Season, n))).ToHashSet();
        return series.Episodes.FirstOrDefault(e => e.Season > 0 &&
            (e.Episodes ?? []).Any(n => !seen.Contains((e.Season, n))));
    }
}

public static class TitleCorrection
{
    /// <summary>Builds a manual correction from typed text, or null if any needed value is invalid.</summary>
    public static ParsedTitle? Create(string path, TitleKind kind, string title, string year, string season, string episode, string episodeTitle)
    {
        title = title.Trim();
        if (kind == TitleKind.Unmatched) return new(kind, path, title);
        if (title.Length == 0) return null;
        if (kind == TitleKind.Movie)
        {
            if (year.Trim().Length == 0) return new(kind, path, title);
            return int.TryParse(year, out var y) && y is >= 1880 and <= 2100 ? new(kind, path, title, y) : null;
        }
        if (!int.TryParse(season, out var s) || s is < 0 or > 99) return null;
        var numbers = new List<int>();
        foreach (var part in episode.Split(','))
        {
            if (!int.TryParse(part, out var n) || n is < 0 or > 999) return null;
            numbers.Add(n);
        }
        return new(kind, path, title, null, s, numbers.Distinct().Order().ToArray(), episodeTitle.Trim());
    }
}

public static class PosterFiles
{
    /// <summary>Local poster names to try, most specific first. Season folders also look in the series folder.</summary>
    public static IEnumerable<string> Candidates(string video)
    {
        var folder = Path.GetDirectoryName(video);
        if (folder is null) yield break;
        string[] names = [Path.GetFileNameWithoutExtension(video), "poster", "folder", "cover"];
        var parent = Path.GetFileName(folder).StartsWith("Season", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(folder) : null;
        foreach (var dir in new[] { folder, parent })
            if (dir is not null)
                foreach (var name in names)
                    foreach (var ext in new[] { ".jpg", ".png" })
                        yield return Path.Combine(dir, name + ext);
    }
}
