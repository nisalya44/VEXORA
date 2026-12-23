using System.Globalization;
using System.Text;
namespace Vexora.Core;

// Phase 6E: chapter editor. Separate from ChapterRules, which only cleans lists for playback display.

/// <summary>One chapter as stored in a file. Nanoseconds, so Matroska precision survives.</summary>
public sealed record MediaChapter(long StartNs, long EndNs, string Title);

/// <summary>The chapters the file had when it was opened, and the ones to write.</summary>
public sealed record ChapterEdit(IReadOnlyList<MediaChapter> Original, IReadOnlyList<MediaChapter> Wanted);

public sealed record ChapterPlan(string Extension, IReadOnlyList<MediaChapter> Chapters);

public static class ChapterEditRules
{
    public const string IdPrefix = "remux-chapters-";
    public const int MaxChapters = 999, MaxTitle = 500;
    public const long Ms = 1_000_000;
    /// <summary>A last chapter may run this far past the reported duration (container rounding).</summary>
    public const long EndSlackNs = 100 * Ms;

    // Only containers whose chapter writing is covered by an integration test.
    public static readonly IReadOnlyList<ConversionPreset> Formats = MetadataRules.Formats
        .Where(f => f.Extension is ".mp4" or ".m4v" or ".m4a" or ".m4b" or ".mov" or ".mkv" or ".mka" or ".webm" or ".mp3")
        .Select(f => f with { Id = IdPrefix + f.Extension[1..], Name = $"Chapters ({f.Extension[1..].ToUpperInvariant()})" })
        .ToList();

    public static bool IsChapterPreset(ConversionPreset p) => p.Id.StartsWith(IdPrefix, StringComparison.Ordinal);
    public static ConversionPreset? FormatFor(string path) =>
        Formats.FirstOrDefault(p => p.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
    public static string Supported => string.Join(", ", Formats.Select(f => f.Extension));

    /// <summary>MP4-family chapters cannot hold gaps: they start at zero, follow each other and end with the media (some FFmpeg builds stretch the last one).</summary>
    public static bool NeedsContiguous(ConversionPreset p) => p.Muxer is "mp4" or "mov" or "ipod";

    public static long? DurationNs(SourceProbe s) => s.Seconds is > 0 ? (long)Math.Round(s.Seconds.Value * 1e9) : null;

    /// <summary>Titles become single clean lines; blank ones are numbered.</summary>
    public static IReadOnlyList<MediaChapter> Named(IEnumerable<MediaChapter> list) => list.Select((c, i) =>
    {
        var t = new string((c.Title ?? "").Select(x => char.IsControl(x) ? ' ' : x).ToArray()).Trim();
        return c with { Title = t.Length == 0 ? "Chapter " + (i + 1) : t };
    }).ToList();

    public static string? Validate(IReadOnlyList<MediaChapter> list, long? durationNs, ConversionPreset? format = null)
    {
        if (list.Count > MaxChapters) return $"At most {MaxChapters} chapters are supported.";
        for (int i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var n = "Chapter " + (i + 1);
            if (c == null) return n + " is not valid.";
            if (c.StartNs < 0) return n + " starts before zero.";
            if (durationNs is { } d && c.StartNs >= d) return $"{n} starts at {FormatTime(c.StartNs)}, but the media ends at {FormatTime(d)}. Times are HH:MM:SS, so 20 seconds is 00:00:20.";
            if (c.EndNs - c.StartNs < Ms) return n + " must end after it starts.";
            if (durationNs is { } all && c.EndNs > all + EndSlackNs) return $"{n} ends after the media does ({FormatTime(all)}).";
            if ((c.Title ?? "").Length > MaxTitle) return $"{n}: the title is longer than {MaxTitle} characters.";
            if (i > 0 && c.StartNs < list[i - 1].EndNs) return n + " overlaps the chapter before it or is out of order.";
            if (format != null && NeedsContiguous(format) && Math.Abs(c.StartNs - (i == 0 ? 0 : list[i - 1].EndNs)) > Ms)
                return $"{n}: {format.Extension[1..].ToUpperInvariant()} cannot store gaps (the first chapter starts at 0 and each starts where the previous ends). Use Close gaps.";
        }
        if (format != null && NeedsContiguous(format) && list.Count > 0 && durationNs is { } total && total - list[^1].EndNs > EndSlackNs)
            return $"Chapter {list.Count}: in {format.Extension[1..].ToUpperInvariant()} the last chapter must end with the media. Use Close gaps.";
        return null;
    }

    /// <summary>Starts a chapter at a time: splits the chapter there, or fills the free space.</summary>
    public static (IReadOnlyList<MediaChapter> List, int Index, string? Error) Add(IReadOnlyList<MediaChapter> list, long atNs, long? durationNs)
    {
        if (atNs < 0 || durationNs is { } d && atNs >= d) return (list, -1, "That time is outside the media.");
        if (list.Any(c => Math.Abs(c.StartNs - atNs) < Ms)) return (list, -1, "A chapter already starts there.");
        var result = list.ToList();
        int at = result.FindIndex(c => c.StartNs > atNs);
        if (at < 0) at = result.Count;
        long end;
        if (at > 0 && result[at - 1].EndNs > atNs) { end = result[at - 1].EndNs; result[at - 1] = result[at - 1] with { EndNs = atNs }; }
        else if (at < result.Count) end = result[at].StartNs;
        else if (durationNs is { } all) end = all;
        else return (list, -1, "The duration is unknown, so a chapter cannot be added after the last one.");
        result.Insert(at, new(atNs, end, ""));
        return (result, at, null);
    }

    /// <summary>With <paramref name="contiguous"/>, the neighbour takes over the removed time.</summary>
    public static IReadOnlyList<MediaChapter> Remove(IReadOnlyList<MediaChapter> list, int i, bool contiguous)
    {
        var result = list.ToList();
        var gone = result[i];
        result.RemoveAt(i);
        if (contiguous && result.Count > 0)
        {
            if (i > 0) result[i - 1] = result[i - 1] with { EndNs = gone.EndNs };
            else result[0] = result[0] with { StartNs = gone.StartNs };
        }
        return result;
    }

    /// <summary>Swaps a chapter with its neighbour. Each keeps its title and length, so the order stays chronological.</summary>
    public static IReadOnlyList<MediaChapter> Move(IReadOnlyList<MediaChapter> list, int i, int direction)
    {
        int first = direction < 0 ? i - 1 : i;
        if (first < 0 || first + 1 >= list.Count) return list;
        var result = list.ToList();
        var (a, b) = (list[first], list[first + 1]);
        result[first] = b with { StartNs = a.StartNs, EndNs = a.StartNs + (b.EndNs - b.StartNs) };
        result[first + 1] = a with { StartNs = b.EndNs - (a.EndNs - a.StartNs), EndNs = b.EndNs };
        return result;
    }

    public static IReadOnlyList<MediaChapter> CloseGaps(IReadOnlyList<MediaChapter> list, long? durationNs = null) => list.Select((c, i) => c with
    {
        StartNs = i == 0 ? 0 : c.StartNs,
        EndNs = i + 1 < list.Count ? list[i + 1].StartNs : durationNs ?? c.EndNs,
    }).ToList();

    public static string FormatTime(long ns)
    {
        long ms = (Math.Max(0, ns) + Ms / 2) / Ms;
        return TimeFormat.Format(ms) + "." + (ms % 1000).ToString("000", CultureInfo.InvariantCulture);
    }

    /// <summary>VEXORA's usual time formats, with an optional fraction: HH:MM:SS.mmm.</summary>
    public static bool TryParseTime(string? text, out long ns)
    {
        ns = 0;
        var parts = (text ?? "").Trim().Split('.');
        if (parts.Length > 2 || !TimeFormat.TryParse(parts[0], out var ms)) return false;
        long fraction = 0;
        if (parts.Length == 2)
        {
            if (parts[1].Length is 0 or > 9 || !parts[1].All(char.IsAsciiDigit)) return false;
            fraction = long.Parse(parts[1].PadRight(9, '0'), CultureInfo.InvariantCulture);
        }
        ns = ms * Ms + fraction;
        return true;
    }

    // ---- FFmetadata ----

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s) { if (c is '=' or ';' or '#' or '\\' or '\n') sb.Append('\\'); sb.Append(c); }
        return sb.ToString();
    }

    public static string Export(IEnumerable<MediaChapter> list)
    {
        var sb = new StringBuilder(";FFMETADATA1\n");
        foreach (var c in Named(list))
            sb.Append(CultureInfo.InvariantCulture, $"[CHAPTER]\nTIMEBASE=1/1000000000\nSTART={c.StartNs}\nEND={c.EndNs}\ntitle={Escape(c.Title)}\n");
        return sb.ToString();
    }

    /// <summary>Reads the chapters of an FFmetadata file. Anything malformed rejects the whole file.</summary>
    public static (IReadOnlyList<MediaChapter>? Chapters, string? Error) Parse(string text)
    {
        // Split into logical lines; a backslash keeps the next character, including a new line.
        var lines = new List<List<(char C, bool Escaped)>> { new() };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length) lines[^1].Add((text[++i], true));
            else if (text[i] == '\n') lines.Add(new());
            else if (text[i] != '\r') lines[^1].Add((text[i], false));
        }
        static string Str(IEnumerable<(char C, bool E)> x) => new(x.Select(p => p.C).ToArray());
        if (!Str(lines[0]).TrimStart('\uFEFF').StartsWith(";FFMETADATA", StringComparison.Ordinal)) return (null, "This is not an FFmetadata file.");

        var result = new List<MediaChapter>();
        Dictionary<string, string>? chapter = null;
        string? error = null;
        void Close()
        {
            if (chapter == null || error != null) return;
            var tb = chapter.GetValueOrDefault("TIMEBASE", "1/1000000000").Split('/');
            static bool Int(string? s, out long v) => long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v);
            if (tb.Length != 2 || !Int(tb[0], out var num) || !Int(tb[1], out var den) || num <= 0 || den <= 0
                || !Int(chapter.GetValueOrDefault("START"), out var start) || !Int(chapter.GetValueOrDefault("END"), out var end)
                || ToNs(start, num, den) is not { } a || ToNs(end, num, den) is not { } b)
                error = $"Chapter {result.Count + 1} has missing or invalid times.";
            else result.Add(new(a, b, chapter.GetValueOrDefault("title", "")));
        }
        foreach (var line in lines.Skip(1))
        {
            if (line.Count == 0 || !line[0].Escaped && line[0].C is ';' or '#') continue;
            if (!line[0].Escaped && line[0].C == '[') { Close(); chapter = Str(line) == "[CHAPTER]" ? new(StringComparer.Ordinal) : null; continue; }
            int eq = line.FindIndex(p => p.C == '=' && !p.Escaped);
            if (eq < 0) return (null, "The file has a line without \"=\".");
            if (chapter != null) chapter[Str(line.Take(eq))] = Str(line.Skip(eq + 1));
        }
        Close();
        if (error != null) return (null, error);
        return result.Count == 0 ? (null, "The file has no chapters.") : (result, null);
    }

    /// <summary>value × num/den seconds in nanoseconds, or null when out of range.</summary>
    public static long? ToNs(long value, long num, long den)
    {
        try
        {
            var ns = (Int128)value * num * 1_000_000_000 / den;
            return ns > long.MaxValue || ns < long.MinValue ? null : (long)ns;
        }
        catch (OverflowException) { return null; }
    }

    // ---- remux pipeline ----

    public static (RemuxPlan? Plan, string? Error) Plan(ConversionPreset p, RemuxSettings s, SourceProbe source)
    {
        if (s.Chapters is not { Wanted: not null, Original: not null } edit) return (null, "There are no chapter changes.");
        if (!IsChapterPreset(p)) return (null, "Chapters cannot be written to this format.");
        if (Validate(edit.Wanted, DurationNs(source), p) is { } bad) return (null, bad);
        if (DurationNs(source) == null) return (null, "The duration of this file is unknown, so chapters cannot be checked.");
        if (MetadataRules.WhyNot(p, source) is { } why) return (null, why);
        var streams = MetadataRules.Streams(p, source);
        if (!s.Streams.SequenceEqual(streams.Select(RemuxStreamPick.From)) || !source.Chapters.SequenceEqual(edit.Original))
            return (null, "The file changed since it was opened. Load it again.");
        return (new RemuxPlan(streams, true, true) { Chapters = new(p.Extension, Named(edit.Wanted)) }, null);
    }

    public static (string? Error, IReadOnlyList<string> Notes) Verify(ConversionPreset p, ChapterPlan plan, SourceProbe source, SourceProbe output)
    {
        // Streams, duration and tags follow the metadata editor's checks; chapters are compared below.
        var (error, notes) = MetadataRules.Verify(p, new TagPlan(plan.Extension, new Dictionary<string, string>()),
            source with { Streams = MetadataRules.Streams(p, source), ChapterCount = plan.Chapters.Count }, output);
        if (error != null) return (error, notes);
        if (output.Chapters.Count != plan.Chapters.Count) return ("The output does not have the expected chapters.", notes);
        long slack = p.Muxer is "matroska" or "webm" ? 1000 : Ms;
        for (int i = 0; i < plan.Chapters.Count; i++)
        {
            var (w, h) = (plan.Chapters[i], output.Chapters[i]);
            // An MP4 last chapter ends with the file, whose length can shift slightly in the copy.
            long endSlack = i == plan.Chapters.Count - 1 && NeedsContiguous(p) ? EndSlackNs : slack;
            if (w.Title != h.Title || Math.Abs(w.StartNs - h.StartNs) > slack || Math.Abs(w.EndNs - h.EndNs) > endSlack)
                return ($"Chapter {i + 1} was not written correctly (expected \"{w.Title}\" {FormatTime(w.StartNs)}-{FormatTime(w.EndNs)}, got \"{h.Title}\" {FormatTime(h.StartNs)}-{FormatTime(h.EndNs)}).", notes);
        }
        return (null, notes);
    }
}
