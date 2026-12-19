namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 3D: media information and codec inspector.
// Plain, immutable data and orchestration only. Nothing here touches LibVLC, WPF or the player:
// the engine is reached through IMediaInspector, and everything it returns is copied into the records below
// before any native object is released, so a window can never bind to a disposed Media.
// ---------------------------------------------------------------------------------------------

/// <summary>How far reading a file's media information got. Reading can fail without the file being broken.</summary>
public enum ParseOutcome
{
    /// <summary>The read is still running.</summary>
    Pending,
    /// <summary>No read was started (for example because the file does not exist).</summary>
    NotAttempted,
    Done,
    Failed,
    /// <summary>LibVLC decided not to parse this media (it only parses local files by default).</summary>
    Skipped,
    /// <summary>The time limit passed and the read was stopped.</summary>
    Timeout,
    /// <summary>The user (or a newer request) cancelled the read.</summary>
    Canceled,
    /// <summary>The inspection engine could not be used (for example it was already shut down).</summary>
    Unavailable,
}

/// <summary>360-degree viewpoint reported by a video track. All zeros means the file did not report one.</summary>
public sealed record ViewpointInfo(float Yaw, float Pitch, float Roll, float Fov)
{
    public bool IsDefault => Yaw == 0 && Pitch == 0 && Roll == 0 && Fov == 0;
}

/// <summary>One video stream exactly as the parser reported it. Zero / -1 / null mean "not reported", never a real value.</summary>
public sealed record VideoStreamInfo(
    int Id, string? Description, string? Language, string? CodecName, string? CodecFourcc, string? OriginalFourcc,
    uint Bitrate, int Profile, int Level, uint Width, uint Height, uint SarNum, uint SarDen,
    uint FrameRateNum, uint FrameRateDen, string? Orientation, string? Projection, ViewpointInfo? Viewpoint);

/// <summary>One audio stream exactly as the parser reported it.</summary>
public sealed record AudioStreamInfo(
    int Id, string? Description, string? Language, string? CodecName, string? CodecFourcc, string? OriginalFourcc,
    uint Bitrate, int Profile, int Level, uint Channels, uint SampleRate);

/// <summary>One subtitle stream embedded in the media file. External subtitle files are never represented by this type.</summary>
public sealed record SubtitleStreamInfo(
    int Id, string? Description, string? Language, string? CodecName, string? CodecFourcc, string? OriginalFourcc,
    uint Bitrate, string? Encoding);

/// <summary>One embedded tag (artist, album, ...). Only tags that really have a value are ever created.</summary>
public sealed record MetadataEntry(string Key, string Label, string Value);

/// <summary>Everything one parse of a media file produced. A snapshot: it holds no native object.</summary>
public sealed record RawMediaScan(
    ParseOutcome Outcome, string? Message, bool IsParsed, long DurationMs, string? MediaType, string? Mrl,
    IReadOnlyList<VideoStreamInfo> Video, IReadOnlyList<AudioStreamInfo> Audio, IReadOnlyList<SubtitleStreamInfo> Subtitles,
    int OtherTrackCount, IReadOnlyList<MetadataEntry> Metadata)
{
    public static RawMediaScan Empty(ParseOutcome outcome, string? message = null) => new(
        outcome, message, false, -1, null, null,
        Array.Empty<VideoStreamInfo>(), Array.Empty<AudioStreamInfo>(), Array.Empty<SubtitleStreamInfo>(), 0, Array.Empty<MetadataEntry>());

    public bool HasTracks => Video.Count + Audio.Count + Subtitles.Count + OtherTrackCount > 0;
    public bool HasData => HasTracks || Metadata.Count > 0 || DurationMs > 0;
}

/// <summary>Reads the media information of one file. Implemented on top of the application's existing LibVLC instance.</summary>
public interface IMediaInspector
{
    /// <summary>
    /// Parses a file without playing it. Must not block the caller's thread, must honour <paramref name="ct"/>, and must release
    /// every native object before it returns. Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    Task<RawMediaScan> ScanAsync(string path, int timeoutMs, CancellationToken ct);
}

/// <summary>Windows file-system facts about one file. Built with FileInfo; never throws.</summary>
public sealed record FileDetails(
    string FullPath, string FileName, string Extension, bool Exists, long? SizeBytes,
    DateTime? CreatedLocal, DateTime? ModifiedLocal, DateTime? AccessedLocal,
    string? Attributes, bool IsReadOnly, string? Error, FileFingerprint? Fingerprint)
{
    /// <summary>
    /// Reads the file's properties. Missing files, disconnected drives, permission problems and a file that changes while it is
    /// being read all come back as a normal result with <see cref="Error"/> set. Call it off the UI thread: a network drive can be slow.
    /// </summary>
    public static FileDetails Read(string? path)
    {
        string raw = (path ?? "").Trim();
        string full = raw, name = "", ext = "";
        try { if (raw.Length > 0) full = Path.GetFullPath(raw); } catch { /* keep the text as typed */ }
        try { name = Path.GetFileName(full); ext = Path.GetExtension(full); } catch { }

        if (raw.Length == 0) return Missing(full, name, ext, "No file was given.");
        try
        {
            var fi = new FileInfo(full);
            if (!fi.Exists)
            {
                string why;
                try
                {
                    var root = Path.GetPathRoot(full);
                    if (Directory.Exists(full)) why = "This path is a folder, not a media file.";
                    else if (!string.IsNullOrEmpty(root) && !Directory.Exists(root)) why = "The drive or network location is not available. It may be disconnected.";
                    else why = "The file was not found. It may have been moved, renamed or deleted.";
                }
                catch { why = "The file was not found."; }
                return Missing(full, name, ext, why);
            }
            long size = fi.Length;
            var attrs = fi.Attributes;
            return new FileDetails(
                full, name, ext, true, size, Stamp(fi.CreationTime), Stamp(fi.LastWriteTime), Stamp(fi.LastAccessTime),
                attrs.ToString(), (attrs & FileAttributes.ReadOnly) != 0, null, new FileFingerprint(size, fi.LastWriteTimeUtc.Ticks));
        }
        catch (UnauthorizedAccessException) { return Missing(full, name, ext, "Windows denied access to this file (permission problem)."); }
        catch (Exception ex) { return Missing(full, name, ext, "The file information could not be read: " + ex.Message); }
    }

    private static FileDetails Missing(string full, string name, string ext, string why) =>
        new(full, name, ext, false, null, null, null, null, null, false, why, null);

    /// <summary>Windows reports 1601 for a timestamp that does not exist.</summary>
    private static DateTime? Stamp(DateTime t) => t.Year < 1700 ? null : t;
}

/// <summary>
/// Remembers finished scans so reopening the same file is instant. An entry is valid only while the file's size and modified time
/// are exactly what they were (a cheap fingerprint, never a hash of the media). Small and bounded; holds no native objects.
/// </summary>
public sealed class MediaScanCache
{
    private sealed class Entry { public FileFingerprint Fingerprint; public RawMediaScan Scan = null!; public long Stamp; }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _items = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;

    public int Capacity { get; }
    public MediaScanCache(int capacity = 24) => Capacity = Math.Max(1, capacity);

    public int Count { get { lock (_lock) return _items.Count; } }

    private static string Key(string path) => ResumeRules.NormalizePath(path);

    public bool TryGet(string path, FileFingerprint fingerprint, out RawMediaScan scan)
    {
        string key = Key(path);
        lock (_lock)
        {
            if (_items.TryGetValue(key, out var e))
            {
                if (e.Fingerprint == fingerprint) { e.Stamp = ++_clock; scan = e.Scan; return true; }
                _items.Remove(key);                                    // the file changed: the old answer is no longer true
            }
        }
        scan = null!;
        return false;
    }

    public void Put(string path, FileFingerprint fingerprint, RawMediaScan scan)
    {
        string key = Key(path);
        lock (_lock)
        {
            _items[key] = new Entry { Fingerprint = fingerprint, Scan = scan, Stamp = ++_clock };
            while (_items.Count > Capacity)
            {
                string? oldest = null; long best = long.MaxValue;
                foreach (var kv in _items) if (kv.Value.Stamp < best) { best = kv.Value.Stamp; oldest = kv.Key; }
                if (oldest == null) break;
                _items.Remove(oldest);
            }
        }
    }

    public void Clear() { lock (_lock) _items.Clear(); }
}

/// <summary>Where the playback engine currently is. A snapshot taken once; it never updates by itself.</summary>
public sealed record PlaybackDiagnostics(
    string State, long PositionMs, long DurationMs, bool? Seekable, string? ActiveAudio, string? ActiveSubtitle,
    double? Speed, string? AudioDevice, string? EngineVersion, DateTime CapturedAt);

/// <summary>
/// What is only known for the media that is loaded in the player right now: which tracks are selected, the subtitle files the user
/// added, chapters, and a diagnostics snapshot. Null for a file that is merely being inspected.
/// </summary>
public sealed record LiveContext(
    int? ActiveAudioId, int? ActiveSubtitleId, IReadOnlyList<string> ExternalSubtitles,
    IReadOnlyList<ChapterInfo>? Chapters, PlaybackDiagnostics? Diagnostics);

/// <summary>An immutable snapshot of everything shown for one file. Copying and exporting use this, never a live player object.</summary>
public sealed record MediaReport(string RequestedPath, DateTime GeneratedAt, FileDetails Details, RawMediaScan Scan, LiveContext? Live = null)
{
    public bool IsPending => Scan.Outcome == ParseOutcome.Pending;
}

/// <summary>
/// Reads a file's properties and parses it through <see cref="IMediaInspector"/>. One native parse runs at a time, finished scans are cached
/// by file fingerprint, and a missing or unreadable file still produces a complete report. It never plays, seeks or changes anything.
/// </summary>
public sealed class MediaInspectionService
{
    public const int DefaultTimeoutMs = 15_000;

    private readonly IMediaInspector _inspector;
    private readonly MediaScanCache _cache;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _timeoutMs;

    public MediaInspectionService(IMediaInspector inspector, MediaScanCache? cache = null, int timeoutMs = DefaultTimeoutMs)
    {
        _inspector = inspector;
        _cache = cache ?? new MediaScanCache();
        _timeoutMs = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMs;       // never an indefinite parse for ordinary local files
    }

    public int TimeoutSeconds => Math.Max(1, _timeoutMs / 1000);

    /// <summary>The fast first step: file-system facts, so the window has something real to show while the parse runs.</summary>
    public Task<FileDetails> ReadFileAsync(string path, CancellationToken ct) => Task.Run(() => FileDetails.Read(path), ct);

    /// <summary>The slow step: parses the media. Throws <see cref="OperationCanceledException"/> when cancelled.</summary>
    public async Task<RawMediaScan> ScanAsync(string path, FileDetails details, bool forceRefresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!details.Exists) return RawMediaScan.Empty(ParseOutcome.NotAttempted, details.Error);
        if (!forceRefresh && details.Fingerprint is { } known && _cache.TryGet(path, known, out var cached)) return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RawMediaScan scan;
            try { scan = await _inspector.ScanAsync(path, _timeoutMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return RawMediaScan.Empty(ParseOutcome.Unavailable, ex.Message); }

            if (scan.Outcome == ParseOutcome.Timeout && string.IsNullOrEmpty(scan.Message))
                scan = scan with { Message = $"Reading took longer than {TimeoutSeconds} seconds and was stopped." };

            // Only a clean result for a file that did not change while it was read is worth keeping.
            if (scan.Outcome == ParseOutcome.Done && details.Fingerprint is { } before && FileFingerprint.TryRead(path) == before)
                _cache.Put(path, before, scan);
            return scan;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Both steps in one call. The window uses the two steps separately so it can show file details immediately.</summary>
    public async Task<MediaReport> InspectAsync(string path, bool forceRefresh, CancellationToken ct)
    {
        var details = await ReadFileAsync(path, ct).ConfigureAwait(false);
        var scan = await ScanAsync(path, details, forceRefresh, ct).ConfigureAwait(false);
        return new MediaReport(path, DateTime.Now, details, scan);
    }
}
