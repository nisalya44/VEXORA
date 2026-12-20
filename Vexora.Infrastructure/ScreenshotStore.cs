using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Screenshot catalogue in %LocalAppData%\VEXORA\screenshots.json, separate from settings, bookmarks and resume data.
/// Changes are applied to the in-memory list first; saving always writes the newest state, so an older save can never overwrite a newer one.
/// </summary>
public sealed class ScreenshotStore : IScreenshotStore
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

    public IReadOnlyList<ScreenshotRecord> Snapshot()
    {
        lock (_gate) return _catalog.Items.ToList();
    }

    public async Task<bool> AddAsync(ScreenshotRecord record)
    {
        lock (_gate)
        {
            if (_catalog.Items.Count >= ScreenshotCatalog.MaxItems) return false;
            var norm = ScreenshotPaths.Normalize(record.ImagePath);
            if (_catalog.Items.Any(i => string.Equals(ScreenshotPaths.Normalize(i.ImagePath), norm, StringComparison.OrdinalIgnoreCase))) return false;
            if (string.IsNullOrWhiteSpace(record.Id) || _catalog.Items.Any(i => i.Id == record.Id)) record.Id = Guid.NewGuid().ToString("N");
            _catalog.Items.Add(record);
            _rev++;
        }
        await SaveAsync();
        return true;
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
