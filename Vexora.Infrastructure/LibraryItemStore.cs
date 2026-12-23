using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Atomic, backup-aware JSON file helpers shared by the library stores.</summary>
internal static class SafeJsonFile
{
    /// <summary>Writes to a temp file, flushes it to disk, keeps the previous good copy as .bak (never a damaged one) and swaps the new file in.</summary>
    public static async Task WriteAtomicAsync(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            await using var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false));
            await w.WriteAsync(json);
            await w.FlushAsync();
            fs.Flush(true);
        }
        if (File.Exists(path) && IsValidJson(path)) File.Copy(path, path + ".bak", true);
        File.Move(tmp, path, true);
    }

    public static bool IsValidJson(string path)
    {
        try { using var s = File.OpenRead(path); using var d = JsonDocument.Parse(s); return true; }
        catch { return false; }
    }

    /// <summary>Returns the first of the main file and its backup that parses as JSON, or null. A damaged main file is copied aside once so nothing is lost.</summary>
    public static JsonDocument? ReadFirstValid(string path, UrlVault? vault = null)
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var json = File.ReadAllText(candidate);
                return JsonDocument.Parse(vault == null ? json : vault.Open(json));
            }
            catch
            {
                if (candidate == path) { try { File.Copy(path, path + ".corrupt", true); } catch { } vault?.Migrate(path); }
            }
        }
        return null;
    }
}

/// <summary>
/// Persists the library catalog in two files inside the VEXORA data folder:
///  - library-items.json  what the user decided (favorites, tags, title overrides, removed items), keyed by normalized full path. Small.
///  - library-index.json  what scans learned (names, sizes, dates, added date, missing state). Larger, rewritten after a scan.
/// Every change goes through <see cref="UpdateAsync{T}"/>, which runs one at a time, so concurrent updates never lose each other.
/// Malformed files never crash the player: a bad entry is skipped, a bad file falls back to its backup, then to empty.
/// </summary>
public sealed class JsonLibraryItemStore
{
    public const string UserFile = "library-items.json", IndexFile = "library-index.json";
    private const int FormatVersion = 1;
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = false };

    private readonly string _dir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LibraryCatalog? _catalog;

    public JsonLibraryItemStore(string directory) => _dir = directory;
    public string DataDirectory => _dir;
    public string UserPath => Path.Combine(_dir, UserFile);
    public string IndexPath => Path.Combine(_dir, IndexFile);

    /// <summary>How many damaged entries were skipped by the last load (for diagnostics and tests).</summary>
    public int SkippedEntries { get; private set; }

    private static List<T> ReadEntries<T>(JsonDocument? doc, ref int skipped)
    {
        var list = new List<T>();
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var el in items.EnumerateArray())
        {
            try { var e = el.Deserialize<T>(Opt); if (e != null) list.Add(e); else skipped++; }
            catch { skipped++; }                                   // one damaged entry never costs the rest
        }
        return list;
    }

    private LibraryCatalog LoadLocked()
    {
        if (_catalog != null) return _catalog;
        var cat = new LibraryCatalog();
        int skipped = 0;
        using (var u = SafeJsonFile.ReadFirstValid(UserPath)) cat.LoadUser(ReadEntries<LibraryUserEntry>(u, ref skipped));
        using (var i = SafeJsonFile.ReadFirstValid(IndexPath)) cat.LoadIndex(ReadEntries<LibraryIndexEntry>(i, ref skipped));
        cat.MarkSaved(true, true);
        SkippedEntries = skipped;
        return _catalog = cat;
    }

    private async Task SaveLockedAsync(LibraryCatalog cat)
    {
        try
        {
            if (cat.UserDirty)
            {
                await SafeJsonFile.WriteAtomicAsync(UserPath, JsonSerializer.Serialize(new { Version = FormatVersion, Items = cat.UserEntries().ToList() }, Opt));
                cat.MarkSaved(true, false);
            }
            if (cat.IndexDirty)
            {
                await SafeJsonFile.WriteAtomicAsync(IndexPath, JsonSerializer.Serialize(new { Version = FormatVersion, Items = cat.IndexEntries().ToList() }, Opt));
                cat.MarkSaved(false, true);
            }
        }
        catch { /* best effort: a full disk or a locked file must never crash the player; the data stays in memory and is retried on the next change */ }
    }

    /// <summary>The records the library shows, as loaded from disk (or as last changed in this session).</summary>
    public Task<List<LibraryItemRecord>> LoadVisibleAsync() => UpdateAsync(c => c.Snapshot(true));

    /// <summary>
    /// Runs <paramref name="change"/> on the catalog while holding the store's lock, then saves whatever it changed.
    /// Whatever <paramref name="change"/> returns is handed back; return copies (for example <see cref="LibraryCatalog.Snapshot"/>), never the catalog itself.
    /// </summary>
    public async Task<T> UpdateAsync<T>(Func<LibraryCatalog, T> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var cat = await Task.Run(LoadLocked).ConfigureAwait(false);
            T result = change(cat);
            await SaveLockedAsync(cat).ConfigureAwait(false);
            return result;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Persists <see cref="MediaSummaryCache"/> in library-metadata-cache.json. Entries for files that changed are dropped on the next lookup anyway.</summary>
public sealed class JsonMediaSummaryStore
{
    public const string FileName = "library-metadata-cache.json";
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = false };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonMediaSummaryStore(string directory) => _path = Path.Combine(directory, FileName);

    public async Task<List<MediaSummaryCacheEntry>> LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var list = new List<MediaSummaryCacheEntry>();
                using var doc = SafeJsonFile.ReadFirstValid(_path);
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
                foreach (var el in items.EnumerateArray())
                    try { var e = el.Deserialize<MediaSummaryCacheEntry>(Opt); if (e?.Summary != null) list.Add(e); } catch { }
                return list;
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(IEnumerable<MediaSummaryCacheEntry> entries)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await SafeJsonFile.WriteAtomicAsync(_path, JsonSerializer.Serialize(new { Version = 1, Items = entries.ToList() }, Opt)).ConfigureAwait(false); }
        catch { /* a cache: losing a save only means re-reading the file later */ }
        finally { _gate.Release(); }
    }
}

/// <summary>What a finished rescan produced.</summary>
public sealed record LibraryRescanResult(List<LibraryItemRecord> Records, LibraryMergeResult Merge, IReadOnlyList<string> SkippedFolders, int Excluded = 0);

/// <summary>
/// Scans the library folders and merges the result into the stored catalog. The catalog is only touched after a scan finished completely:
/// a cancelled or failed scan throws before anything is merged, so the last successful library is exactly what it was.
/// </summary>
public sealed class LibraryIndexer
{
    private readonly IMediaScanner _scanner;
    private readonly JsonLibraryItemStore _store;
    private readonly Func<DateTime> _clock;

    public LibraryIndexer(IMediaScanner scanner, JsonLibraryItemStore store, Func<DateTime>? utcNow = null)
    {
        _scanner = scanner; _store = store; _clock = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<LibraryRescanResult> RescanAsync(IReadOnlyList<string> folders, ScanOptions options, bool hideMissing, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var report = folders.Count == 0 ? new ScanReport(new List<LibraryItem>(), Array.Empty<string>()) : await _scanner.ScanDetailedAsync(folders, progress, ct, options).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();                       // last chance to leave the stored library untouched
        // A drive can disconnect while it is being read without raising an error: its files must not be treated as deleted.
        var skipped = report.SkippedFolders.Concat(folders.Select(LibraryRules.Key).Where(f => f.Length > 0 && !Directory.Exists(f)))
            .Distinct(LibraryRules.PathComparer).ToList();
        var policy = new LibraryMergePolicy(folders, options.IncludeSubfolders, hideMissing, skipped);
        DateTime now = _clock();
        return await _store.UpdateAsync(c =>
        {
            var merge = c.Merge(report.Items, policy, now, File.Exists);
            return new LibraryRescanResult(c.Snapshot(true), merge, skipped, c.ExcludedCount);
        }).ConfigureAwait(false);
    }
}
