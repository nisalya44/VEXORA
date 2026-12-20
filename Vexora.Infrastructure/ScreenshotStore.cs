using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Screenshot catalogue in %LocalAppData%\VEXORA\screenshots.json, separate from settings, bookmarks and resume data.
/// Changes are applied to the in-memory list first; saving always writes the newest state, so an older save can never overwrite a newer one.
/// </summary>
public sealed class ScreenshotStore : IScreenshotCatalogue
{
    private readonly string _dir;
    private readonly string _file;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private ScreenshotCatalog _catalog = new();
    private long _rev, _savedRev;

    public ScreenshotStore(string? directory = null)
    {
        _dir = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VEXORA");
        _file = Path.Combine(_dir, "screenshots.json");
    }

    public string FilePath => _file;

    /// <summary>Raised after any change that reached the catalogue (add, edit, remove, clear, folder change). May come from any thread.</summary>
    public event Action? Changed;
    private void RaiseChanged() { try { Changed?.Invoke(); } catch { /* a faulty listener must never break saving */ } }

    public string CaptureFolder
    {
        get { lock (_gate) return string.IsNullOrWhiteSpace(_catalog.CaptureFolder) ? ScreenshotPaths.DefaultFolder() : _catalog.CaptureFolder!; }
    }

    public async Task LoadAsync()
    {
        ScreenshotCatalog? loaded = null;
        foreach (var candidate in new[] { _file, _file + ".bak" })      // a damaged main file falls back to the last good copy
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                loaded = ScreenshotJson.TryParse(await File.ReadAllTextAsync(candidate));
                if (loaded != null) break;
            }
            catch { /* unreadable: try the next copy */ }
        }
        lock (_gate) { _catalog = loaded ?? new ScreenshotCatalog(); _rev++; _savedRev = _rev; }
    }

    /// <summary>Independent copies of the records, so callers can keep them without racing the store's own list.</summary>
    public IReadOnlyList<ScreenshotRecord> Snapshot()
    {
        lock (_gate) return _catalog.Items.Select(i => i.Clone()).ToList();
    }

    public ScreenshotRecord? Find(string id)
    {
        lock (_gate) return _catalog.Items.FirstOrDefault(i => i.Id == id)?.Clone();
    }

    public bool ContainsImage(string path)
    {
        var norm = ScreenshotPaths.Normalize(path);
        lock (_gate) return _catalog.Items.Any(i => string.Equals(ScreenshotPaths.Normalize(i.ImagePath), norm, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> AddAsync(ScreenshotRecord record)
    {
        lock (_gate)
        {
            if (_catalog.Items.Count >= ScreenshotCatalog.MaxItems) return false;
            var norm = ScreenshotPaths.Normalize(record.ImagePath);
            if (_catalog.Items.Any(i => string.Equals(ScreenshotPaths.Normalize(i.ImagePath), norm, StringComparison.OrdinalIgnoreCase))) return false;
            if (string.IsNullOrWhiteSpace(record.Id) || _catalog.Items.Any(i => i.Id == record.Id)) record.Id = Guid.NewGuid().ToString("N");
            _catalog.Items.Add(record.Clone());                       // the store keeps its own copy
            _rev++;
        }
        await SaveAsync();
        RaiseChanged();
        return true;
    }

    public async Task<bool> UpdateAsync(string id, Action<ScreenshotRecord> edit)
    {
        lock (_gate)
        {
            var rec = _catalog.Items.FirstOrDefault(i => i.Id == id);
            if (rec == null) return false;
            var keepId = rec.Id; var keepPath = rec.ImagePath;
            edit(rec);
            rec.Id = keepId; rec.ImagePath = keepPath;                  // an edit never changes identity or which picture this is
            ScreenshotCatalog.CleanFields(rec);
            _rev++;
        }
        await SaveAsync();
        RaiseChanged();
        return true;
    }

    public async Task<int> RemoveAsync(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
        int removed;
        lock (_gate)
        {
            removed = _catalog.Items.RemoveAll(i => set.Contains(i.Id));
            if (removed > 0) _rev++;
        }
        if (removed == 0) return 0;
        await SaveAsync();
        RaiseChanged();
        return removed;
    }

    public async Task<int> ClearAsync()
    {
        int removed;
        lock (_gate) { removed = _catalog.Items.Count; if (removed > 0) { _catalog.Items.Clear(); _rev++; } }
        if (removed == 0) return 0;
        await SaveAsync();
        RaiseChanged();
        return removed;
    }

    public async Task SetCaptureFolderAsync(string? folder)
    {
        lock (_gate)
        {
            _catalog.CaptureFolder = string.IsNullOrWhiteSpace(folder) ? null : ScreenshotPaths.Normalize(folder);
            _rev++;
        }
        await SaveAsync();
        RaiseChanged();
    }

    /// <summary>Saves the newest state. Safe to call from several places at once.</summary>
    public async Task SaveAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            string json; long rev;
            lock (_gate)
            {
                if (_savedRev >= _rev) return;                         // a newer save already covered this change
                rev = _rev;
                json = ScreenshotJson.Serialize(_catalog);
            }
            Directory.CreateDirectory(_dir);
            var tmp = _file + ".tmp";
            await File.WriteAllTextAsync(tmp, json);
            if (File.Exists(_file) && ScreenshotJson.TryParse(await File.ReadAllTextAsync(_file)) != null)
                File.Copy(_file, _file + ".bak", true);                // keep the previous good copy, never replace it with a damaged one
            File.Move(tmp, _file, true);
            lock (_gate) _savedRev = Math.Max(_savedRev, rev);
        }
        catch { /* best effort: the catalogue must never crash the player; the in-memory list stays and the next change retries */ }
        finally { _writeLock.Release(); }
    }
}
