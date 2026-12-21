using System.Text.Json.Serialization;
namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 4A: the library catalog. Pure logic, no WPF, no disk, no LibVLC.
// The catalog remembers every media file the library has seen plus what the user decided about it (favorite, tags, title override).
// A file is identified by its normalized full path. A rescan only updates facts about files; it never removes user decisions.
// ---------------------------------------------------------------------------------------------

/// <summary>Whether a catalog entry is shown in the library.</summary>
public enum LibraryItemState
{
    /// <summary>Found by the last scan.</summary>
    Present = 0,
    /// <summary>Known earlier, inside a library folder, but the file is gone (moved, deleted, drive disconnected). Shown with a Missing badge.</summary>
    Missing = 1,
    /// <summary>Known but not part of the library right now (its folder was removed, scan rules exclude it, or the user chose Hide missing). Kept so user data survives.</summary>
    Hidden = 2,
}

/// <summary>One catalog entry. Mutable and owned by <see cref="LibraryCatalog"/>; everything that leaves the catalog is a copy.</summary>
public sealed class LibraryItemRecord
{
    public string Path { get; set; } = "";

    // facts learned from scans (stored in library-index.json)
    public string Name { get; set; } = "";
    public bool IsVideo { get; set; }
    public long Size { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public DateTime? AddedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))] public LibraryItemState State { get; set; } = LibraryItemState.Hidden;

    // decisions made by the user (stored in library-items.json)
    public bool Favorite { get; set; }
    public List<string> Tags { get; set; } = new();
    public string? TitleOverride { get; set; }
    /// <summary>The user used "Remove from Library". The file is untouched; rescans do not bring it back until it is restored.</summary>
    public bool Excluded { get; set; }

    public bool HasUserData => Favorite || Tags.Count > 0 || !string.IsNullOrEmpty(TitleOverride) || Excluded;
    public bool IsVisible => State != LibraryItemState.Hidden && !Excluded;

    public LibraryItemRecord Copy() => new()
    {
        Path = Path, Name = Name, IsVideo = IsVideo, Size = Size, ModifiedUtc = ModifiedUtc, AddedUtc = AddedUtc, LastSeenUtc = LastSeenUtc, State = State,
        Favorite = Favorite, Tags = new List<string>(Tags), TitleOverride = TitleOverride, Excluded = Excluded,
    };
}

/// <summary>How a scan result is merged into the catalog.</summary>
public sealed record LibraryMergePolicy(
    IReadOnlyList<string> Folders, bool IncludeSubfolders, bool HideMissing, IReadOnlyCollection<string>? UnreachableFolders = null);

public sealed record LibraryMergeResult(int Added, int Updated, int Missing, int Hidden, int Visible);

public static class LibraryRules
{
    public const int MaxTags = 20, MaxTagLength = 40, MaxTitleLength = 200;

    /// <summary>The stable identifier of a file: its full, trimmed path. Comparisons are case-insensitive like Windows.</summary>
    public static string Key(string? path) => BookmarkRules.NormalizePath(path);

    public static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>Trims, removes control characters, drops empty and duplicate (case-insensitive) tags and applies the size limits.</summary>
    public static List<string> CleanTags(IEnumerable<string?>? tags)
    {
        var result = new List<string>();
        if (tags == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var t = BookmarkRules.CleanText(raw, MaxTagLength, false);
            t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (t.Length == 0 || !seen.Add(t)) continue;
            result.Add(t);
            if (result.Count >= MaxTags) break;
        }
        return result;
    }

    /// <summary>Splits a typed tag list ("action, 2020; favourite") into clean tags.</summary>
    public static List<string> ParseTags(string? text) => CleanTags((text ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries));

    public static string? CleanTitle(string? title)
    {
        var t = BookmarkRules.CleanText(title, MaxTitleLength, false);
        return t.Length == 0 ? null : t;
    }

    /// <summary>True if <paramref name="path"/> is inside <paramref name="folder"/> (directly, or at any depth when <paramref name="recursive"/>).</summary>
    public static bool IsUnder(string path, string folder, bool recursive)
    {
        string f = Key(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        string p = Key(path);
        if (f.Length == 0 || p.Length == 0) return false;
        if (recursive)
            return p.Length > f.Length + 1 && p.StartsWith(f, StringComparison.OrdinalIgnoreCase) && (p[f.Length] == System.IO.Path.DirectorySeparatorChar || p[f.Length] == System.IO.Path.AltDirectorySeparatorChar);
        string? dir = System.IO.Path.GetDirectoryName(p);
        return dir != null && string.Equals(dir.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar), f, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The user-decision part of a record, as stored in library-items.json.</summary>
public sealed class LibraryUserEntry
{
    public string Path { get; set; } = "";
    public bool Favorite { get; set; }
    public List<string> Tags { get; set; } = new();
    public string? TitleOverride { get; set; }
    public bool Excluded { get; set; }
}

/// <summary>The scan-fact part of a record, as stored in library-index.json.</summary>
public sealed class LibraryIndexEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsVideo { get; set; }
    public long Size { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public DateTime? AddedUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))] public LibraryItemState State { get; set; }
}

/// <summary>
/// All known media files and the user's decisions about them. Not thread-safe by itself: the store serializes every access.
/// Duplicate paths (different spelling of the same path) collapse into one entry.
/// </summary>
public sealed class LibraryCatalog
{
    private readonly Dictionary<string, LibraryItemRecord> _items = new(LibraryRules.PathComparer);

    /// <summary>User decisions changed since they were last saved.</summary>
    public bool UserDirty { get; private set; }
    /// <summary>Scan facts changed since they were last saved.</summary>
    public bool IndexDirty { get; private set; }
    public int Count => _items.Count;

    public void MarkSaved(bool user, bool index) { if (user) UserDirty = false; if (index) IndexDirty = false; }

    private LibraryItemRecord GetOrAdd(string key)
    {
        if (!_items.TryGetValue(key, out var r)) _items[key] = r = new LibraryItemRecord { Path = key };
        return r;
    }

    // ---- loading (from storage; never marks anything dirty) ----

    public void LoadUser(IEnumerable<LibraryUserEntry> entries)
    {
        foreach (var e in entries)
        {
            string key = LibraryRules.Key(e.Path);
            if (key.Length == 0) continue;
            var r = GetOrAdd(key);                                   // a duplicate entry merges into the first one
            r.Favorite |= e.Favorite;
            r.Excluded |= e.Excluded;
            r.Tags = LibraryRules.CleanTags(r.Tags.Concat(e.Tags ?? new()));
            r.TitleOverride ??= LibraryRules.CleanTitle(e.TitleOverride);
        }
    }

    public void LoadIndex(IEnumerable<LibraryIndexEntry> entries)
    {
        foreach (var e in entries)
        {
            string key = LibraryRules.Key(e.Path);
            if (key.Length == 0) continue;
            var r = GetOrAdd(key);
            r.Name = e.Name ?? ""; r.IsVideo = e.IsVideo; r.Size = Math.Max(0, e.Size);
            r.ModifiedUtc = e.ModifiedUtc; r.AddedUtc = e.AddedUtc; r.LastSeenUtc = e.LastSeenUtc;
            r.State = Enum.IsDefined(e.State) ? e.State : LibraryItemState.Hidden;
        }
    }

    // ---- reading ----

    public LibraryItemRecord? Get(string path) => _items.TryGetValue(LibraryRules.Key(path), out var r) ? r.Copy() : null;

    /// <summary>Copies of the records. By default only the ones the library shows.</summary>
    public List<LibraryItemRecord> Snapshot(bool visibleOnly = true) => _items.Values.Where(r => !visibleOnly || r.IsVisible).Select(r => r.Copy()).ToList();

    public IEnumerable<LibraryUserEntry> UserEntries() => _items.Values.Where(r => r.HasUserData).Select(r => new LibraryUserEntry
        { Path = r.Path, Favorite = r.Favorite, Tags = new List<string>(r.Tags), TitleOverride = r.TitleOverride, Excluded = r.Excluded });

    /// <summary>Facts worth keeping: every file a scan has seen (entries without user data that left the library were already pruned by Merge).</summary>
    public IEnumerable<LibraryIndexEntry> IndexEntries() => _items.Values.Where(r => r.Name.Length > 0).Select(r => new LibraryIndexEntry
        { Path = r.Path, Name = r.Name, IsVideo = r.IsVideo, Size = r.Size, ModifiedUtc = r.ModifiedUtc, AddedUtc = r.AddedUtc, LastSeenUtc = r.LastSeenUtc, State = r.State });

    // ---- merging a scan ----

    /// <summary>
    /// Brings the catalog up to date with a finished scan. Files found are Present (new ones get <paramref name="nowUtc"/> as their added date).
    /// Files known earlier but not found: outside every library folder -> Hidden; inside one and gone -> Missing (or Hidden if the user chose to hide missing files,
    /// unless their folder could not be read at all); inside one but still on disk -> Hidden (the scan rules exclude them now).
    /// Nothing here deletes an entry that has user data, and nothing touches a file on disk.
    /// </summary>
    public LibraryMergeResult Merge(IEnumerable<LibraryItem> scanned, LibraryMergePolicy policy, DateTime nowUtc, Func<string, bool> fileExists)
    {
        int added = 0, updated = 0;
        var seen = new HashSet<string>(LibraryRules.PathComparer);
        foreach (var item in scanned)
        {
            string key = LibraryRules.Key(item.Path);
            if (key.Length == 0 || !seen.Add(key)) continue;
            bool isNew = !_items.TryGetValue(key, out var r);
            r ??= GetOrAdd(key);
            if (isNew || r.AddedUtc == null) { r.AddedUtc = nowUtc; if (isNew) added++; }
            string name = item.Name.Length > 0 ? item.Name : System.IO.Path.GetFileName(key);
            if (!isNew && (r.Name != name || r.Size != item.Size || r.ModifiedUtc != item.ModifiedUtc || r.State != LibraryItemState.Present || r.IsVideo != item.IsVideo)) updated++;
            r.Name = name; r.IsVideo = item.IsVideo; r.Size = item.Size; r.ModifiedUtc = item.ModifiedUtc; r.LastSeenUtc = nowUtc; r.State = LibraryItemState.Present;
        }

        var unreachable = policy.UnreachableFolders ?? Array.Empty<string>();
        foreach (var r in _items.Values)
        {
            if (seen.Contains(r.Path)) continue;
            var newState = LibraryItemState.Hidden;
            if (r.Name.Length > 0 && policy.Folders.Any(f => LibraryRules.IsUnder(r.Path, f, policy.IncludeSubfolders)))
            {
                bool underUnreachable = unreachable.Any(f => LibraryRules.IsUnder(r.Path, f, true));
                if (underUnreachable) newState = LibraryItemState.Missing;
                else if (!fileExists(r.Path)) newState = policy.HideMissing ? LibraryItemState.Hidden : LibraryItemState.Missing;
            }
            r.State = newState;
        }

        // Entries with no user data that are not part of the library carry nothing worth keeping.
        foreach (var key in _items.Where(kv => kv.Value.State == LibraryItemState.Hidden && !kv.Value.HasUserData).Select(kv => kv.Key).ToList()) _items.Remove(key);

        IndexDirty = true;
        int missing = _items.Values.Count(r => r.IsVisible && r.State == LibraryItemState.Missing);
        return new LibraryMergeResult(added, updated, missing, _items.Values.Count(r => r.State == LibraryItemState.Hidden), _items.Values.Count(r => r.IsVisible));
    }

    // ---- user decisions ----

    public int SetFavorite(IEnumerable<string> paths, bool favorite)
    {
        int n = 0;
        foreach (var p in paths)
            if (_items.TryGetValue(LibraryRules.Key(p), out var r) && r.Favorite != favorite) { r.Favorite = favorite; n++; }
        if (n > 0) UserDirty = true;
        return n;
    }

    /// <summary>Replaces the tags of one file. Returns false if the file is unknown.</summary>
    public bool SetTags(string path, IEnumerable<string?> tags)
    {
        if (!_items.TryGetValue(LibraryRules.Key(path), out var r)) return false;
        var clean = LibraryRules.CleanTags(tags);
        if (!clean.SequenceEqual(r.Tags)) { r.Tags = clean; UserDirty = true; }
        return true;
    }

    /// <summary>Adds and/or removes tags on many files at once (bulk tagging). Other tags of each file are kept.</summary>
    public int ChangeTags(IEnumerable<string> paths, IEnumerable<string?> add, IEnumerable<string?> remove)
    {
        var toAdd = LibraryRules.CleanTags(add);
        var toRemove = new HashSet<string>(LibraryRules.CleanTags(remove), StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var p in paths)
        {
            if (!_items.TryGetValue(LibraryRules.Key(p), out var r)) continue;
            var next = LibraryRules.CleanTags(r.Tags.Where(t => !toRemove.Contains(t)).Concat(toAdd));
            if (next.SequenceEqual(r.Tags)) continue;
            r.Tags = next; n++;
        }
        if (n > 0) UserDirty = true;
        return n;
    }

    /// <summary>Sets or clears (null / empty) the display title. The file on disk is never renamed.</summary>
    public bool SetTitle(string path, string? title)
    {
        if (!_items.TryGetValue(LibraryRules.Key(path), out var r)) return false;
        var clean = LibraryRules.CleanTitle(title);
        if (clean != r.TitleOverride) { r.TitleOverride = clean; UserDirty = true; }
        return true;
    }

    /// <summary>Takes files out of the library. Their user data is kept and the files are not touched. Returns how many changed.</summary>
    public int Exclude(IEnumerable<string> paths)
    {
        int n = 0;
        foreach (var p in paths)
            if (_items.TryGetValue(LibraryRules.Key(p), out var r) && !r.Excluded) { r.Excluded = true; n++; }
        if (n > 0) UserDirty = true;
        return n;
    }

    /// <summary>Brings back everything the user removed from the library (they appear again after the next scan or immediately if still present).</summary>
    public int RestoreExcluded()
    {
        int n = 0;
        foreach (var r in _items.Values) if (r.Excluded) { r.Excluded = false; n++; }
        if (n > 0) UserDirty = true;
        return n;
    }

    public int ExcludedCount => _items.Values.Count(r => r.Excluded);
}
