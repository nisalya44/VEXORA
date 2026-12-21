namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 4A: deeper metadata for library files. Read lazily (selected files only), remembered by file fingerprint.
// ---------------------------------------------------------------------------------------------

/// <summary>One remembered summary, valid only for the exact size and modified time it was read at.</summary>
public sealed class MediaSummaryCacheEntry
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long ModifiedUtcTicks { get; set; }
    public MediaSummary? Summary { get; set; }
}

/// <summary>
/// Remembers media summaries by file fingerprint (size + modified time, never a hash of the media).
/// A lookup with a different fingerprint removes the entry: the file changed, so the old answer is no longer true. Thread-safe and bounded.
/// </summary>
public sealed class MediaSummaryCache
{
    private sealed class Slot { public FileFingerprint Fingerprint; public MediaSummary Summary = null!; public long Stamp; }

    private readonly object _lock = new();
    private readonly Dictionary<string, Slot> _items = new(LibraryRules.PathComparer);
    private long _clock;

    public int Capacity { get; }
    public MediaSummaryCache(int capacity = 50_000) => Capacity = Math.Max(1, capacity);

    /// <summary>Changes whenever an entry is added, replaced or removed. Lets the owner save only when something changed.</summary>
    public int Revision { get; private set; }
    public int Count { get { lock (_lock) return _items.Count; } }

    public bool TryGet(string path, FileFingerprint fingerprint, out MediaSummary summary)
    {
        string key = LibraryRules.Key(path);
        lock (_lock)
        {
            if (_items.TryGetValue(key, out var s))
            {
                if (s.Fingerprint == fingerprint) { s.Stamp = ++_clock; summary = s.Summary; return true; }
                _items.Remove(key); Revision++;                     // the file changed: forget what we knew
            }
        }
        summary = null!;
        return false;
    }

    public void Put(string path, FileFingerprint fingerprint, MediaSummary summary)
    {
        lock (_lock)
        {
            _items[LibraryRules.Key(path)] = new Slot { Fingerprint = fingerprint, Summary = summary, Stamp = ++_clock };
            Revision++;
            if (_items.Count > Capacity)
                foreach (var k in _items.OrderBy(kv => kv.Value.Stamp).Take(_items.Count - Capacity).Select(kv => kv.Key).ToList()) _items.Remove(k);
        }
    }

    public void Remove(string path) { lock (_lock) if (_items.Remove(LibraryRules.Key(path))) Revision++; }

    public List<MediaSummaryCacheEntry> Snapshot()
    {
        lock (_lock) return _items.Select(kv => new MediaSummaryCacheEntry
            { Path = kv.Key, Size = kv.Value.Fingerprint.Size, ModifiedUtcTicks = kv.Value.Fingerprint.ModifiedUtcTicks, Summary = kv.Value.Summary }).ToList();
    }

    public void Load(IEnumerable<MediaSummaryCacheEntry> entries)
    {
        lock (_lock)
            foreach (var e in entries)
                if (e.Summary != null && !string.IsNullOrWhiteSpace(e.Path))
                    _items[LibraryRules.Key(e.Path)] = new Slot { Fingerprint = new FileFingerprint(e.Size, e.ModifiedUtcTicks), Summary = e.Summary, Stamp = ++_clock };
    }

    /// <summary>The summary that is still valid for a catalog record, judged by the facts the last scan stored (no disk access).</summary>
    public MediaSummary? Peek(LibraryItemRecord r)
    {
        if (r.ModifiedUtc == null) return null;
        var fp = new FileFingerprint(r.Size, r.ModifiedUtc.Value.ToUniversalTime().Ticks);
        string key = LibraryRules.Key(r.Path);
        lock (_lock) return _items.TryGetValue(key, out var s) && s.Fingerprint == fp ? s.Summary : null;
    }
}

/// <summary>What the details panel shows for one file.</summary>
public sealed record LibraryDetails(FileDetails File, MediaSummary? Summary, ParseOutcome Outcome, string? Message, bool FromCache);

/// <summary>
/// Reads the details of one library file on demand. Uses the application's existing <see cref="MediaInspectionService"/> (one parse at a time,
/// no second LibVLC, no playback), keeps the compact result in <see cref="MediaSummaryCache"/> and never parses during a folder scan.
/// </summary>
public sealed class LibraryMetadataService
{
    private readonly MediaInspectionService _inspection;
    private readonly MediaSummaryCache _cache;

    public LibraryMetadataService(MediaInspectionService inspection, MediaSummaryCache cache) { _inspection = inspection; _cache = cache; }

    public MediaSummaryCache Cache => _cache;

    /// <summary>Throws <see cref="OperationCanceledException"/> when the request became stale (the selection moved on).</summary>
    public async Task<LibraryDetails> GetAsync(string path, CancellationToken ct)
    {
        var file = await _inspection.ReadFileAsync(path, ct).ConfigureAwait(false);
        if (!file.Exists || file.Fingerprint is not { } fp) return new LibraryDetails(file, null, ParseOutcome.NotAttempted, file.Error, false);
        if (_cache.TryGet(path, fp, out var cached)) return new LibraryDetails(file, cached, ParseOutcome.Done, null, true);

        var scan = await _inspection.ScanAsync(path, file, false, ct).ConfigureAwait(false);
        if (scan.Outcome != ParseOutcome.Done) return new LibraryDetails(file, null, scan.Outcome, scan.Message, false);
        var summary = MediaSummary.From(scan);
        if (FileFingerprint.TryRead(path) == fp) _cache.Put(path, fp, summary);       // keep it only if the file did not change meanwhile
        return new LibraryDetails(file, summary, ParseOutcome.Done, null, false);
    }
}
