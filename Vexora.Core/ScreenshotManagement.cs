namespace Vexora.Core;

// ===== Phase 3E (chunk 2): everything the Screenshot Manager decides, as pure logic with no WPF and no LibVLC. =====

public enum ScreenshotFilterKind { All, CurrentMedia, Recent, Favorites, Missing }
public enum ScreenshotSort { Newest, Oldest, Alphabetical, LargestImage }

/// <summary>What the gallery is currently showing: search text, one filter, one sort order.</summary>
public sealed record ScreenshotQuery(string? Search, ScreenshotFilterKind Filter, ScreenshotSort Sort, string? CurrentMediaPath);

public static class ScreenshotQueryEngine
{
    /// <summary>How many days count as "recent".</summary>
    public const int RecentDays = 7;

    /// <summary>
    /// Filters, searches and sorts. Pure and fast: it never touches the disk. <paramref name="isMissing"/> reads a cached answer
    /// (the manager checks files once in the background), so typing in the search box never causes file-system calls.
    /// Every search word must match somewhere in the title, source title, source file name, notes or tags.
    /// </summary>
    public static List<ScreenshotRecord> Apply(IEnumerable<ScreenshotRecord> items, ScreenshotQuery q, Func<ScreenshotRecord, bool> isMissing, DateTime utcNow)
    {
        IEnumerable<ScreenshotRecord> r = items;
        switch (q.Filter)
        {
            case ScreenshotFilterKind.CurrentMedia:
                if (string.IsNullOrWhiteSpace(q.CurrentMediaPath)) return new();
                var cur = ScreenshotPaths.Normalize(q.CurrentMediaPath!);
                r = r.Where(x => !string.IsNullOrWhiteSpace(x.SourcePath) && string.Equals(ScreenshotPaths.Normalize(x.SourcePath!), cur, StringComparison.OrdinalIgnoreCase));
                break;
            case ScreenshotFilterKind.Favorites: r = r.Where(x => x.Favorite); break;
            case ScreenshotFilterKind.Recent: { var from = utcNow - TimeSpan.FromDays(RecentDays); r = r.Where(x => x.CapturedUtc >= from); break; }
            case ScreenshotFilterKind.Missing: r = r.Where(isMissing); break;
        }

        var words = (q.Search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0) r = r.Where(x => words.All(w => Matches(x, w)));

        return q.Sort switch
        {
            ScreenshotSort.Oldest => r.OrderBy(x => x.CapturedUtc).ThenBy(x => x.Id, StringComparer.Ordinal).ToList(),
            ScreenshotSort.Alphabetical => r.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ThenByDescending(x => x.CapturedUtc).ToList(),
            ScreenshotSort.LargestImage => r.OrderByDescending(x => (long)x.Width * x.Height).ThenByDescending(x => x.CapturedUtc).ToList(),
            _ => r.OrderByDescending(x => x.CapturedUtc).ThenBy(x => x.Id, StringComparer.Ordinal).ToList(),
        };
    }

    private static bool Matches(ScreenshotRecord x, string word)
    {
        bool Has(string? s) => !string.IsNullOrEmpty(s) && s.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Has(x.DisplayName) || Has(x.SourceTitle) || Has(x.Notes)) return true;
        if (!string.IsNullOrWhiteSpace(x.SourcePath) && Has(Path.GetFileName(x.SourcePath))) return true;
        return x.Tags != null && x.Tags.Any(Has);
    }
}

/// <summary>Text shown in the gallery, details panel and viewer. Unknown values read as "Unknown", never as an invented value.</summary>
public static class ScreenshotFormat
{
    public const string Unknown = "Unknown";

    /// <summary>"00:45:32" for a playback time in milliseconds, or "Unknown" (imported images have no playback time).</summary>
    public static string Timestamp(long? ms)
    {
        if (ms is not { } v || v < 0) return Unknown;
        var t = TimeSpan.FromMilliseconds(v);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }

    public static string Resolution(int w, int h) => w > 0 && h > 0 ? $"{w} × {h}" : Unknown;

    public static string FileSize(long bytes)
    {
        if (bytes <= 0) return Unknown;
        string[] unit = { "B", "KB", "MB", "GB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < unit.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? v.ToString("0") : v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)) + " " + unit[i];
    }

    /// <summary>"20 December 2026" for a captured screenshot, "Imported 20 December 2026" for an imported one (its real capture date is not known).</summary>
    public static string Date(ScreenshotRecord r)
    {
        var d = r.CapturedUtc.ToLocalTime().ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        return r.Imported ? "Imported " + d : d;
    }

    public static string DateTimeText(ScreenshotRecord r)
    {
        var d = r.CapturedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return r.Imported ? "Imported " + d : d;
    }

    /// <summary>Tags as one editable line ("a, b, c").</summary>
    public static string JoinTags(IEnumerable<string>? tags) => string.Join(", ", tags ?? Array.Empty<string>());

    /// <summary>Tags typed as one line. Commas and semicolons separate them; blanks, repeats and overlong tags are dropped.</summary>
    public static List<string> ParseTags(string? text) =>
        ScreenshotCatalog.CleanTags((text ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries));
}

public enum DeleteVerdict
{
    /// <summary>A screenshot VEXORA captured (or an import that was copied into the screenshot folder): safe to delete after a normal confirmation.</summary>
    Allowed,
    /// <summary>An image that was imported by reference and lives outside the screenshot folder, so it is the user's own file: needs an extra, explicit confirmation.</summary>
    NeedsExtraConfirmation,
    /// <summary>Never deleted: not an absolute image path, a drive root, or anything that is not a picture.</summary>
    Refused,
}

public static class ScreenshotDeletePolicy
{
    /// <summary>True for a rooted path with an image extension that is not a drive root. This alone is never enough to delete: the record must also be in the catalogue.</summary>
    public static bool IsSafeImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0) return false;
        try
        {
            if (!Path.IsPathRooted(path)) return false;
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(Path.GetFileName(full)) || string.Equals(full.TrimEnd('\\', '/'), root?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return false;
            return ScreenshotPaths.HasImageExtension(full);
        }
        catch { return false; }
    }

    /// <summary>Decides whether the picture file of a catalogue record may be deleted. Source videos are never part of this: only <c>ImagePath</c> is ever looked at.</summary>
    public static DeleteVerdict Evaluate(ScreenshotRecord record, string captureFolder)
    {
        if (!IsSafeImagePath(record.ImagePath)) return DeleteVerdict.Refused;
        if (!record.Imported) return DeleteVerdict.Allowed;
        return ScreenshotPaths.IsInsideFolder(record.ImagePath, captureFolder) ? DeleteVerdict.Allowed : DeleteVerdict.NeedsExtraConfirmation;
    }
}

public static class ScreenshotImporter
{
    /// <summary>Formats the import dialog offers. WebP is left out on purpose: the built-in WPF decoder does not read it unless a Windows codec is installed.</summary>
    public static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".bmp" };
    public const string DialogFilter = "Images|*.png;*.jpg;*.jpeg;*.bmp|All files|*.*";

    public static bool IsSupported(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A catalogue entry for an existing image. Real size and pixel dimensions only; no playback time (unknown), no source media unless the user gave one.
    /// The date is the moment of import and is shown as "Imported ...", never as a capture date.
    /// </summary>
    public static ScreenshotRecord BuildRecord(string imagePath, int width, int height, long fileSize, DateTime utcNow, string? sourcePath = null)
    {
        var r = new ScreenshotRecord
        {
            ImagePath = ScreenshotPaths.Normalize(imagePath),
            Width = width, Height = height, FileSize = fileSize,
            CapturedUtc = utcNow, Imported = true,
            TimestampMs = null, DurationMs = null,
        };
        if (!string.IsNullOrWhiteSpace(sourcePath)) { r.SourcePath = sourcePath; r.SourceTitle = Path.GetFileNameWithoutExtension(sourcePath); }
        ScreenshotCatalog.CleanFields(r);
        return r;
    }
}

/// <summary>The catalogue operations the Screenshot Manager needs, on top of capturing. Implemented by ScreenshotStore.</summary>
public interface IScreenshotCatalogue : IScreenshotStore
{
    /// <summary>Raised after the catalogue changed (any thread).</summary>
    event Action? Changed;
    ScreenshotRecord? Find(string id);
    bool ContainsImage(string path);
    /// <summary>Applies <paramref name="edit"/> to the record with this id (title, notes, tags, favourite, source), cleans the fields and saves. False when the id is unknown.</summary>
    Task<bool> UpdateAsync(string id, Action<ScreenshotRecord> edit);
    /// <summary>Removes catalogue entries only. Picture files are not touched. Returns how many entries were removed.</summary>
    Task<int> RemoveAsync(IEnumerable<string> ids);
    /// <summary>Removes every catalogue entry. Picture files are not touched. Returns how many entries were removed.</summary>
    Task<int> ClearAsync();
    /// <summary>Chooses another capture folder (null or empty goes back to the default). Existing screenshots stay where they are.</summary>
    Task SetCaptureFolderAsync(string? folder);
}
