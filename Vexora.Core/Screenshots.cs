using System.Text;
using System.Text.Json;
namespace Vexora.Core;

// ===== Phase 3E: screenshot records, naming, path safety and the capture workflow. Pure logic: no WPF, no LibVLC. =====

/// <summary>One screenshot in the catalogue. Lives in screenshots.json only; never mixed into settings, bookmarks or resume data.</summary>
public sealed class ScreenshotRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ImagePath { get; set; } = "";
    public string? SourcePath { get; set; }
    public string? SourceTitle { get; set; }
    /// <summary>Playback time in milliseconds when the frame was captured. Null when unknown (for example an imported image). Never invented.</summary>
    public long? TimestampMs { get; set; }
    public long? DurationMs { get; set; }
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSize { get; set; }
    public string? Title { get; set; }
    public string? Notes { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool Favorite { get; set; }
    /// <summary>True for images added through Import rather than captured by VEXORA.</summary>
    public bool Imported { get; set; }

    public string DisplayName => !string.IsNullOrWhiteSpace(Title) ? Title! : System.IO.Path.GetFileNameWithoutExtension(ImagePath);

    /// <summary>An independent copy, so the UI can hold a record without racing the store's own list.</summary>
    public ScreenshotRecord Clone()
    {
        var c = (ScreenshotRecord)MemberwiseClone();
        c.Tags = new List<string>(Tags ?? new());
        return c;
    }
}

/// <summary>The whole screenshots.json document.</summary>
public sealed class ScreenshotCatalog
{
    public const int MaxItems = 20000;
    public int Version { get; set; } = 1;
    /// <summary>Custom capture folder chosen by the user. Null or empty means the default Pictures\VEXORA\Screenshots folder.</summary>
    public string? CaptureFolder { get; set; }
    public List<ScreenshotRecord> Items { get; set; } = new();

    /// <summary>Repairs a loaded document: drops unusable records, makes ids and image paths unique, clamps values.</summary>
    public ScreenshotCatalog Sanitize()
    {
        var clean = new List<ScreenshotRecord>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Items ?? new())
        {
            if (r == null || string.IsNullOrWhiteSpace(r.ImagePath)) continue;
            if (r.ImagePath.IndexOf('\0') >= 0) continue;
            if (!paths.Add(ScreenshotPaths.Normalize(r.ImagePath))) continue;           // the same image is never listed twice
            if (string.IsNullOrWhiteSpace(r.Id) || !ids.Add(r.Id)) { r.Id = Guid.NewGuid().ToString("N"); ids.Add(r.Id); }
            CleanFields(r);
            clean.Add(r);
            if (clean.Count >= MaxItems) break;
        }
        Items = clean;
        if (string.IsNullOrWhiteSpace(CaptureFolder) || CaptureFolder.IndexOf('\0') >= 0) CaptureFolder = null;
        if (Version < 1) Version = 1;
        return this;
    }

    /// <summary>Clamps and trims one record's fields. Used when a catalogue is loaded and again after every metadata edit.</summary>
    public static void CleanFields(ScreenshotRecord r)
    {
        r.Width = Math.Max(0, r.Width);
        r.Height = Math.Max(0, r.Height);
        r.FileSize = Math.Max(0, r.FileSize);
        if (r.TimestampMs is < 0) r.TimestampMs = null;
        if (r.DurationMs is <= 0) r.DurationMs = null;
        r.Title = Trim(r.Title, 200);
        r.Notes = Trim(r.Notes, 4000);
        r.SourceTitle = Trim(r.SourceTitle, 300);
        r.SourcePath = string.IsNullOrWhiteSpace(r.SourcePath) ? null : r.SourcePath;
        r.Tags = CleanTags(r.Tags);
        if (r.CapturedUtc == default) r.CapturedUtc = DateTime.UtcNow;
        else if (r.CapturedUtc.Kind != DateTimeKind.Utc) r.CapturedUtc = r.CapturedUtc.ToUniversalTime();
    }

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    public static List<string> CleanTags(IEnumerable<string>? tags)
    {
        var result = new List<string>();
        if (tags == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tags)
        {
            var x = (t ?? "").Trim();
            if (x.Length == 0) continue;
            if (x.Length > 40) x = x[..40];
            if (seen.Add(x)) result.Add(x);
            if (result.Count >= 20) break;
        }
        return result;
    }
}

/// <summary>Reads and writes screenshots.json content. Tolerant of missing or unknown fields and of damaged text.</summary>
public static class ScreenshotJson
{
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static string Serialize(ScreenshotCatalog c) => JsonSerializer.Serialize(c, Opt);

    /// <summary>Returns a sanitized catalogue, or null when the text is not a usable catalogue document.</summary>
    public static ScreenshotCatalog? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ScreenshotCatalog>(json, Opt)?.Sanitize(); }
        catch (JsonException) { return null; }
    }
}

/// <summary>File names for captured screenshots.</summary>
public static class ScreenshotNaming
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Makes text safe as part of a Windows file name: no illegal characters, no trailing dots or spaces, no reserved device names, bounded length.</summary>
    public static string Sanitize(string? name, int maxLength = 80)
    {
        var sb = new StringBuilder();
        foreach (var ch in name ?? "")
        {
            if (char.IsControl(ch) || "<>:\"/\\|?*".IndexOf(ch) >= 0) sb.Append('_');
            else if (char.IsWhiteSpace(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var s = sb.ToString();
        while (s.Contains("__")) s = s.Replace("__", "_");
        s = s.Trim('_', '.', ' ');
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd('_', '.', ' ');
        if (s.Length == 0) s = "Screenshot";
        if (Reserved.Contains(s)) s = "_" + s;
        return s;
    }

    /// <summary>"Movie_Name_20261220_103045.png" from the media title and the local capture time.</summary>
    public static string BuildFileName(string? mediaTitle, DateTime localTime) =>
        Sanitize(mediaTitle) + "_" + localTime.ToString("yyyyMMdd_HHmmss") + ".png";

    /// <summary>Returns a path in <paramref name="folder"/> that does not exist yet, adding _2, _3 ... when the name is taken.</summary>
    public static string UniquePath(string folder, string fileName, Func<string, bool> exists)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = Path.Combine(folder, fileName);
        for (int i = 2; exists(candidate); i++)
        {
            if (i > 9999) { candidate = Path.Combine(folder, stem + "_" + Guid.NewGuid().ToString("N")[..8] + ext); break; }
            candidate = Path.Combine(folder, stem + "_" + i + ext);
        }
        return candidate;
    }
}

/// <summary>Path handling and the rules that stop deletion from touching anything that is not a screenshot we own.</summary>
public static class ScreenshotPaths
{
    public static string DefaultFolder()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
            pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        return Path.Combine(pictures, "VEXORA", "Screenshots");
    }

    public static string Normalize(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return path; }
    }

    /// <summary>True when <paramref name="path"/> is a file strictly inside <paramref name="folder"/> (any depth). ".." tricks and sibling folders with the same prefix do not count.</summary>
    public static bool IsInsideFolder(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder)) return false;
        var f = Normalize(folder) + Path.DirectorySeparatorChar;
        var p = Normalize(path);
        return p.Length > f.Length && p.StartsWith(f, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp" };
    public static bool HasImageExtension(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}

// ===== Capture =====

/// <summary>What the capture workflow needs from the player. Implemented over the existing IPlayer, so no second engine is ever created.</summary>
public interface ISnapshotSource
{
    bool HasVideo { get; }
    long TimeMs { get; }
    long LengthMs { get; }
    bool Snapshot(string path);
}

/// <summary>Adapts the existing <see cref="IPlayer"/>. Reading time and length and requesting a snapshot never change playback.</summary>
public sealed class PlayerSnapshotSource : ISnapshotSource
{
    private readonly IPlayer _player; private readonly Func<bool> _hasVideo;
    public PlayerSnapshotSource(IPlayer player, Func<bool> hasVideo) { _player = player; _hasVideo = hasVideo; }
    public bool HasVideo { get { try { return _hasVideo(); } catch { return false; } } }
    public long TimeMs => _player.Time;
    public long LengthMs => _player.Length;
    public bool Snapshot(string path) => _player.Snapshot(path);
}

public interface IScreenshotStore
{
    string CaptureFolder { get; }
    Task LoadAsync();
    IReadOnlyList<ScreenshotRecord> Snapshot();
    /// <summary>Adds a record and saves. False when the catalogue is full or the image is already listed.</summary>
    Task<bool> AddAsync(ScreenshotRecord record);
}

public enum CaptureFailure { None, NoMedia, NoVideo, BadFolder, Rejected, FileNotReady, BadImage, StoreFull, Canceled }

public sealed record CaptureResult(bool Success, CaptureFailure Failure, string Message, ScreenshotRecord? Record)
{
    public static CaptureResult Ok(ScreenshotRecord r) => new(true, CaptureFailure.None, "Screenshot saved: " + Path.GetFileName(r.ImagePath), r);
    public static CaptureResult Fail(CaptureFailure f, string message) => new(false, f, message, null);
}

/// <summary>
/// Captures the frame the existing player is showing, waits (without blocking the UI) until the PNG really exists, reads its true size
/// and only then registers it. Captures are queued one at a time so two quick presses can never choose the same file name.
/// </summary>
public sealed class ScreenshotCaptureService
{
    private readonly IScreenshotStore _store;
    private readonly Func<string, (int Width, int Height)?> _readSize;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Func<DateTime> _now;
    public TimeSpan ReadyTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(40);

    public ScreenshotCaptureService(IScreenshotStore store, Func<string, (int Width, int Height)?> readImageSize, Func<DateTime>? now = null)
    { _store = store; _readSize = readImageSize; _now = now ?? (() => DateTime.Now); }

    public async Task<CaptureResult> CaptureAsync(ISnapshotSource source, string? mediaPath, CancellationToken ct = default, string? streamTitle = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return CaptureResult.Fail(CaptureFailure.NoMedia, "Open a video first.");
        if (!source.HasVideo) return CaptureResult.Fail(CaptureFailure.NoVideo, "This media has no video picture to capture.");
        try { await _one.WaitAsync(ct); }
        catch (OperationCanceledException) { return CaptureResult.Fail(CaptureFailure.Canceled, "Capture canceled."); }
        string? path = null;
        try
        {
            // Read the real player position right around the request (never the timeline's drag preview).
            long length = source.LengthMs, time = source.TimeMs;
            bool known = length > 0 && time >= 0;
            var folder = _store.CaptureFolder;
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) { return CaptureResult.Fail(CaptureFailure.BadFolder, "The screenshot folder can't be used: " + ex.Message); }

            var when = _now();
            var title = streamTitle ?? Path.GetFileNameWithoutExtension(mediaPath);
            path = ScreenshotNaming.UniquePath(folder, ScreenshotNaming.BuildFileName(title, when), File.Exists);

            bool accepted;
            try { accepted = source.Snapshot(path); }
            catch (Exception ex) { return CaptureResult.Fail(CaptureFailure.Rejected, "The video engine could not take the screenshot: " + ex.Message); }
            if (!accepted) { SafeDelete(path); return CaptureResult.Fail(CaptureFailure.Rejected, "The video engine did not accept the screenshot request."); }

            long size = await WaitForFileAsync(path, ct);
            if (size <= 0) { SafeDelete(path); return CaptureResult.Fail(CaptureFailure.FileNotReady, "The screenshot file did not appear. Try again."); }

            var dims = await Task.Run(() => { try { return _readSize(path); } catch { return null; } }, CancellationToken.None);
            if (dims is not { Width: > 0, Height: > 0 }) { SafeDelete(path); return CaptureResult.Fail(CaptureFailure.BadImage, "The saved screenshot could not be read as an image."); }

            var rec = new ScreenshotRecord
            {
                ImagePath = ScreenshotPaths.Normalize(path),
                SourcePath = streamTitle == null ? mediaPath : null,      // a stream URL is not stored in the catalogue
                SourceTitle = title,
                TimestampMs = known ? time : null,
                DurationMs = length > 0 ? length : null,
                CapturedUtc = when.ToUniversalTime(),
                Width = dims.Value.Width,
                Height = dims.Value.Height,
                FileSize = size,
            };
            if (!await _store.AddAsync(rec)) { SafeDelete(path); return CaptureResult.Fail(CaptureFailure.StoreFull, "The screenshot catalogue is full."); }
            path = null;                                   // registered: keep the file
            return CaptureResult.Ok(rec);
        }
        catch (OperationCanceledException) { return CaptureResult.Fail(CaptureFailure.Canceled, "Capture canceled."); }
        catch (Exception ex) { return CaptureResult.Fail(CaptureFailure.Rejected, "Screenshot failed: " + ex.Message); }
        finally
        {
            if (path != null) SafeDelete(path);            // never leave an unregistered or partial file behind
            _one.Release();
        }
    }

    /// <summary>Waits until the file exists, is not empty, stopped growing and can be opened for reading. Returns its size, or 0 on timeout.</summary>
    private async Task<long> WaitForFileAsync(string path, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ReadyTimeout;
        long last = -1;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 0)
                {
                    if (fi.Length == last)
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        return fi.Length;
                    }
                    last = fi.Length;
                }
            }
            catch (IOException) { last = -1; }               // still being written
            catch (UnauthorizedAccessException) { last = -1; }
            await Task.Delay(PollInterval, ct);
        }
        return 0;
    }

    private static void SafeDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
}
