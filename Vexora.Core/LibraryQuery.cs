namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 4A: search, filter, sort and group. Pure functions over immutable rows, so the whole behaviour is unit tested.
// ---------------------------------------------------------------------------------------------

/// <summary>Which files the library shows. The first three keep the numbers of the old Preferences > Library "default filter".</summary>
public enum LibraryScope { All = 0, Video = 1, Audio = 2, Favorites = 3, RecentlyAdded = 4, RecentlyPlayed = 5, Missing = 6 }

/// <summary>Sort order. NameAsc / NameDesc keep the numbers of the old "default sort". Numeric and date orders put the largest / newest first; unknown values always last.</summary>
public enum LibrarySort { NameAsc = 0, NameDesc = 1, Size = 2, Modified = 3, DateAdded = 4, LastPlayed = 5, Type = 6, Duration = 7 }

public enum LibraryGrouping { None = 0, Folder = 1, Type = 2, Format = 3 }

public enum LibraryDisplayMode { List = 0, Grid = 1 }

/// <summary>Everything that decides what the library shows. <see cref="NowUtc"/> is only set by tests.</summary>
public sealed record LibraryQuery(
    string Search = "", LibraryScope Scope = LibraryScope.All, string? Format = null,
    LibrarySort Sort = LibrarySort.NameAsc, LibraryGrouping Grouping = LibraryGrouping.None, DateTime? NowUtc = null);

/// <summary>Facts read from the media itself (by the metadata inspector). Every value is null when the file did not report it - nothing is guessed.</summary>
public sealed record MediaSummary(
    long? DurationMs, int? Width, int? Height, double? FrameRate, string? VideoCodec, string? AudioCodec,
    int? SampleRate, int? Channels, int? BitrateBps, string? Title, string? Artist, string? Album)
{
    public static MediaSummary From(RawMediaScan scan)
    {
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        static string? Codec(string? name, string? fourcc) => Clean(name) ?? Clean(fourcc);
        string? Tag(string key) => Clean(scan.Metadata.FirstOrDefault(m => m.Key == key)?.Value);

        var v = scan.Video.FirstOrDefault();
        var a = scan.Audio.FirstOrDefault();
        double? fps = v is { FrameRateNum: > 0, FrameRateDen: > 0 } ? Math.Round((double)v.FrameRateNum / v.FrameRateDen, 3) : null;
        uint bitrate = a?.Bitrate ?? 0;
        return new MediaSummary(
            scan.DurationMs > 0 ? scan.DurationMs : null,
            v is { Width: > 0 } ? (int)v.Width : null, v is { Height: > 0 } ? (int)v.Height : null, fps,
            v == null ? null : Codec(v.CodecName, v.CodecFourcc), a == null ? null : Codec(a.CodecName, a.CodecFourcc),
            a is { SampleRate: > 0 } ? (int)a.SampleRate : null, a is { Channels: > 0 } ? (int)a.Channels : null,
            bitrate > 0 && bitrate <= int.MaxValue ? (int)bitrate : null,
            Tag("Title"), Tag("Artist"), Tag("Album"));
    }
}

/// <summary>An immutable view of one library file for display, search and sorting. Built from a catalog record plus optional known media facts.</summary>
public sealed class LibraryRow
{
    private string? _search;

    public LibraryRow(LibraryItemRecord r, MediaSummary? summary = null, DateTime? lastPlayedUtc = null)
    {
        Path = r.Path;
        FileName = r.Name.Length > 0 ? r.Name : System.IO.Path.GetFileName(r.Path);
        Extension = System.IO.Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant();
        IsVideo = r.IsVideo; Size = r.Size; ModifiedUtc = r.ModifiedUtc; AddedUtc = r.AddedUtc; LastPlayedUtc = lastPlayedUtc;
        Favorite = r.Favorite; Tags = r.Tags.ToArray(); TitleOverride = r.TitleOverride; IsMissing = r.State == LibraryItemState.Missing;
        Summary = summary;
        Folder = System.IO.Path.GetDirectoryName(r.Path) ?? "";
        DisplayTitle = !string.IsNullOrEmpty(r.TitleOverride) ? r.TitleOverride : System.IO.Path.GetFileNameWithoutExtension(FileName);
        if (DisplayTitle.Length == 0) DisplayTitle = FileName;
    }

    public string Path { get; }
    /// <summary>Watched state and manual correction, used by the movie and TV rules.</summary>
    public TitleRecord? Titles { get; set; }
    public string FileName { get; }
    /// <summary>Format without the dot, upper case (MP4, FLAC). Empty if the file has no extension.</summary>
    public string Extension { get; }
    public bool IsVideo { get; }
    public string Kind => IsVideo ? "Video" : "Audio";
    public long Size { get; }
    public DateTime? ModifiedUtc { get; }
    public DateTime? AddedUtc { get; }
    public DateTime? LastPlayedUtc { get; }
    public bool Favorite { get; }
    public IReadOnlyList<string> Tags { get; }
    public string? TitleOverride { get; }
    public bool IsMissing { get; }
    public MediaSummary? Summary { get; }
    public string Folder { get; }
    public string DisplayTitle { get; }
    public long? DurationMs => Summary?.DurationMs;
    public string TagsText => string.Join(", ", Tags);

    /// <summary>Lower-cost search haystack: everything a search may match, joined with line breaks so a word can never match across two fields.</summary>
    public string SearchText => _search ??= string.Join('\n',
        new[] { FileName, Path, DisplayTitle, Extension, Summary?.Title, Summary?.Artist, Summary?.Album }.Concat(Tags).Where(s => !string.IsNullOrEmpty(s)));
}

public sealed record LibraryGroup(string? Header, IReadOnlyList<LibraryRow> Rows);

public sealed record LibraryCounts(int Total, int Video, int Audio, int Favorites, int Missing);

public static class LibraryQueryEngine
{
    public const int RecentlyAddedDays = 14;

    public static LibraryCounts Count(IEnumerable<LibraryRow> rows)
    {
        int total = 0, video = 0, audio = 0, fav = 0, missing = 0;
        foreach (var r in rows) { total++; if (r.IsVideo) video++; else audio++; if (r.Favorite) fav++; if (r.IsMissing) missing++; }
        return new LibraryCounts(total, video, audio, fav, missing);
    }

    /// <summary>The formats present in the rows (MP4, MKV, ...), sorted. Used to fill the format filter.</summary>
    public static List<string> Formats(IEnumerable<LibraryRow> rows) =>
        rows.Select(r => r.Extension).Where(e => e.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();

    public static bool Matches(LibraryRow r, LibraryQuery q)
    {
        DateTime now = q.NowUtc ?? DateTime.UtcNow;
        switch (q.Scope)
        {
            case LibraryScope.Video: if (!r.IsVideo) return false; break;
            case LibraryScope.Audio: if (r.IsVideo) return false; break;
            case LibraryScope.Favorites: if (!r.Favorite) return false; break;
            case LibraryScope.RecentlyAdded: if (r.AddedUtc == null || r.AddedUtc.Value < now.AddDays(-RecentlyAddedDays)) return false; break;
            case LibraryScope.RecentlyPlayed: if (r.LastPlayedUtc == null) return false; break;
            case LibraryScope.Missing: if (!r.IsMissing) return false; break;
        }
        if (!string.IsNullOrEmpty(q.Format) && !string.Equals(r.Extension, q.Format.TrimStart('.'), StringComparison.OrdinalIgnoreCase)) return false;
        return MatchesSearch(r, q.Search);
    }

    /// <summary>Every word typed must appear somewhere (name, path, title, format, tags, artist, album). Case-insensitive.</summary>
    public static bool MatchesSearch(LibraryRow r, string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return true;
        string hay = r.SearchText;
        foreach (var word in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (hay.IndexOf(word, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return true;
    }

    public static List<LibraryRow> Filter(IEnumerable<LibraryRow> rows, LibraryQuery q) => rows.Where(r => Matches(r, q)).ToList();

    public static List<LibraryRow> Sort(IEnumerable<LibraryRow> rows, LibrarySort sort)
    {
        static IOrderedEnumerable<LibraryRow> Name(IEnumerable<LibraryRow> q) =>
            q.OrderBy(r => r.DisplayTitle, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase);

        IEnumerable<LibraryRow> result = sort switch
        {
            LibrarySort.NameDesc => rows.OrderByDescending(r => r.DisplayTitle, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase),
            LibrarySort.Size => Tail(rows, r => r.Size),
            LibrarySort.Modified => Tail(rows, r => r.ModifiedUtc?.Ticks),
            LibrarySort.DateAdded => Tail(rows, r => r.AddedUtc?.Ticks),
            LibrarySort.LastPlayed => Tail(rows, r => r.LastPlayedUtc?.Ticks),
            LibrarySort.Duration => Tail(rows, r => r.DurationMs),
            LibrarySort.Type => Name(rows.Where(r => r.IsVideo)).Concat(Name(rows.Where(r => !r.IsVideo))),
            _ => Name(rows),
        };
        return result.ToList();
    }

    /// <summary>Largest / newest first. Rows without a value come last each block ordered by name.</summary>
    private static IEnumerable<LibraryRow> Tail(IEnumerable<LibraryRow> rows, Func<LibraryRow, long?> key)
    {
        var list = rows.ToList();
        var known = list.Where(r => key(r) != null).OrderByDescending(r => key(r)).ThenBy(r => r.DisplayTitle, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase);
        var unknown = list.Where(r => key(r) == null).OrderBy(r => r.DisplayTitle, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase);
        return known.Concat(unknown);
    }

    public static List<LibraryGroup> Group(IReadOnlyList<LibraryRow> sorted, LibraryGrouping grouping)
    {
        if (grouping == LibraryGrouping.None) return new List<LibraryGroup> { new(null, sorted) };
        Func<LibraryRow, string> key = grouping switch
        {
            LibraryGrouping.Folder => r => r.Folder.Length > 0 ? r.Folder : "(no folder)",
            LibraryGrouping.Type => r => r.Kind,
            _ => r => r.Extension.Length > 0 ? r.Extension : "(no extension)",
        };
        var order = grouping == LibraryGrouping.Type ? (Func<string, string>)(h => h == "Video" ? "0" : "1") : h => h;
        return sorted.GroupBy(key, StringComparer.OrdinalIgnoreCase)       // GroupBy keeps the sorted order inside each group
            .OrderBy(g => order(g.Key), StringComparer.OrdinalIgnoreCase)
            .Select(g => new LibraryGroup(g.Key, g.ToList())).ToList();
    }

    /// <summary>Filter, sort and group in one call.</summary>
    public static List<LibraryGroup> Run(IEnumerable<LibraryRow> rows, LibraryQuery q) => Group(Sort(Filter(rows, q), q.Sort), q.Grouping);

    public static List<LibraryRow> Flatten(IEnumerable<LibraryGroup> groups) => groups.SelectMany(g => g.Rows).ToList();
}

/// <summary>Turns catalog records into display rows: attaches the media facts that are known and still valid, and the last played time from the history.</summary>
public static class LibraryViewBuilder
{
    /// <param name="playedUtc">Last played time by normalized path (from the recent-history list). Missing key = never played / not in history.</param>
    public static List<LibraryRow> BuildRows(IEnumerable<LibraryItemRecord> records, MediaSummaryCache? summaries, IReadOnlyDictionary<string, DateTime>? playedUtc)
    {
        var rows = new List<LibraryRow>();
        foreach (var r in records)
        {
            DateTime? played = playedUtc != null && playedUtc.TryGetValue(r.Path, out var t) ? t : null;
            rows.Add(new LibraryRow(r, summaries?.Peek(r), played));
        }
        return rows;
    }

    /// <summary>History entries -> last played time per file (UTC). The newest entry wins when a path is listed twice.</summary>
    public static Dictionary<string, DateTime> PlayedFrom(IEnumerable<RecentEntry> recent)
    {
        var map = new Dictionary<string, DateTime>(LibraryRules.PathComparer);
        foreach (var e in recent)
        {
            if (MediaSource.IsNetwork(e.Path)) continue;               // streams are never library files
            string key = LibraryRules.Key(e.Path);
            if (key.Length == 0) continue;
            var utc = e.LastOpened.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(e.LastOpened, DateTimeKind.Local).ToUniversalTime() : e.LastOpened.ToUniversalTime();
            if (!map.TryGetValue(key, out var old) || utc > old) map[key] = utc;
        }
        return map;
    }
}
