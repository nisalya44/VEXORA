using System.Globalization;
using System.Text;
namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 3B: timeline, chapters and bookmarks.
// Plain data and validation only; the playback engine is reached through IChapterSource and IPlayer.
// ---------------------------------------------------------------------------------------------

public static class TimeFormat
{
    /// <summary>HH:MM:SS. Hours keep counting past 24 (25:15:30) and past 99 (100:00:00); the display never wraps.</summary>
    public static string Format(long ms)
    {
        if (ms < 0) ms = 0;
        long total = ms / 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{total / 3600:00}:{total / 60 % 60:00}:{total % 60:00}");
    }

    /// <summary>"watched / total", or "watched / -left" when <paramref name="showLeft"/> is set.</summary>
    public static string Clock(long timeMs, long lengthMs, bool showLeft)
    {
        // Counted in whole seconds, so watched + left always adds up to the total shown.
        if (!showLeft || lengthMs <= 0) return $"{Format(timeMs)} / {Format(lengthMs)}";
        return $"{Format(timeMs)} / -{Format((lengthMs / 1000 - Math.Max(0, timeMs) / 1000) * 1000)}";
    }

    /// <summary>
    /// Accepts "HH:MM:SS", "MM:SS" or plain seconds. Minutes and seconds must be below 60 when hours are given (and seconds always).
    /// Rejects anything else (signs, decimals, letters, empty fields).
    /// </summary>
    public static bool TryParse(string? text, out long ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length > 3) return false;
        var v = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i].Trim();
            if (p.Length is 0 or > 6 || !p.All(char.IsAsciiDigit)) return false;
            v[i] = long.Parse(p, CultureInfo.InvariantCulture);
        }
        long h = 0, m = 0, s;
        switch (v.Length)
        {
            case 1: s = v[0]; break;
            case 2: m = v[0]; s = v[1]; if (s > 59) return false; break;
            default: h = v[0]; m = v[1]; s = v[2]; if (m > 59 || s > 59 || h > 9999) return false; break;
        }
        ms = (h * 3600 + m * 60 + s) * 1000;
        return true;
    }
}

/// <summary>One chapter as reported by the media itself. Nothing is ever invented.</summary>
public sealed record ChapterInfo(long StartMs, long DurationMs, string Name);

/// <summary>What the playback engine can tell us about chapters. Every call is safe at any time and returns an empty list when there are none.</summary>
public interface IChapterSource
{
    /// <summary>False when the installed engine has no chapter support at all.</summary>
    bool IsSupported { get; }
    IReadOnlyList<ChapterInfo> GetChapters();
}

public static class ChapterRules
{
    /// <summary>Cleans a raw list: sorted, no negative or duplicate starts, nothing past the end (when the length is known), names filled in.</summary>
    public static IReadOnlyList<ChapterInfo> Clean(IEnumerable<ChapterInfo> raw, long mediaLengthMs)
    {
        var list = new List<ChapterInfo>();
        int n = 0;
        foreach (var c in raw.Where(c => c != null && c.StartMs >= 0).OrderBy(c => c.StartMs))
        {
            if (mediaLengthMs > 0 && c.StartMs >= mediaLengthMs) continue;
            if (list.Count > 0 && list[^1].StartMs == c.StartMs) continue;
            n++;
            var name = (c.Name ?? "").Trim();
            list.Add(c with { Name = name.Length == 0 ? "Chapter " + n : name, DurationMs = Math.Max(0, c.DurationMs) });
        }
        // A single "chapter" that is the whole file is how many players report "no chapters": don't show it as navigation.
        return list.Count < 2 ? Array.Empty<ChapterInfo>() : list;
    }

    /// <summary>Index of the chapter that contains <paramref name="timeMs"/>, or -1 when there are no chapters.</summary>
    public static int IndexAt(IReadOnlyList<ChapterInfo> chapters, long timeMs)
    {
        if (chapters.Count == 0) return -1;
        int lo = 0, hi = chapters.Count - 1, found = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (chapters[mid].StartMs <= timeMs) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return found;
    }
}

public sealed class Bookmark
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public long TimeMs { get; set; }
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Modified { get; set; } = DateTime.Now;
}

public static class BookmarkRules
{
    public const int MaxPerMedia = 500, MaxTotal = 5000, MaxName = 120, MaxNote = 1000;
    public const long MaxTimeMs = 10_000L * 3600 * 1000;      // 10,000 hours: far beyond any real media, still safe arithmetic
    public const long DuplicateWindowMs = 1000;                // a second bookmark within one second of an existing one is refused

    /// <summary>Full, trimmed path so the same file always compares equal (comparisons are case-insensitive, like Windows).</summary>
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = path.Trim();
        try { return System.IO.Path.GetFullPath(p); } catch { return p; }
    }

    public static bool SamePath(string? a, string? b) => string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Trims, removes control characters (new lines are kept in notes) and cuts to the limit.</summary>
    public static string CleanText(string? text, int max, bool allowNewLines)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max));
        foreach (char c in text)
        {
            if (char.IsControl(c)) { if (allowNewLines && c is '\n') sb.Append(c); else if (c is '\t' or '\r' or '\n') sb.Append(' '); continue; }
            sb.Append(c);
            if (sb.Length >= max) break;
        }
        return sb.ToString().Trim();
    }

    /// <summary>"Bookmark 1", "Bookmark 2", ...: the lowest number not already used for this media.</summary>
    public static string DefaultName(IEnumerable<Bookmark> existingForMedia)
    {
        var used = new HashSet<string>(existingForMedia.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = 1; ; i++) { var n = "Bookmark " + i; if (!used.Contains(n)) return n; }
    }
}
