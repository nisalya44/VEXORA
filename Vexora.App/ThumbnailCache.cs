using System.IO;
using System.Windows.Media.Imaging;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// Small, frozen thumbnails decoded straight from the saved screenshot files (never from the player, never by seeking).
/// A bounded least-recently-used cache keeps memory flat however large the gallery is, decoding runs on background threads
/// (at most three at a time), and files are opened with sharing so a screenshot is never kept locked.
/// </summary>
public sealed class ThumbnailCache
{
    public const int DecodeWidth = 320;
    private sealed record Entry(string Key, BitmapSource? Image);

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly SemaphoreSlim _decoders = new(3, 3);

    public ThumbnailCache(int capacity = 400) { _capacity = Math.Max(16, capacity); }

    /// <summary>Returns the thumbnail, or null when the file is missing or is not a readable image (so the card can show its "unavailable" state).</summary>
    public async Task<BitmapSource?> GetAsync(string path, int knownWidth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? key = KeyFor(path);                                    // one cheap FileInfo call; null when the file is gone
        if (key == null) return null;
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var hit)) { _lru.Remove(hit); _lru.AddFirst(hit); return hit.Value.Image; }
        }
        await _decoders.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            int width = knownWidth > 0 ? Math.Min(DecodeWidth, knownWidth) : DecodeWidth;     // never enlarge a small image
            var img = await Task.Run(() => Decode(path, width), CancellationToken.None);
            lock (_gate)
            {
                if (!_map.ContainsKey(key))
                {
                    _map[key] = _lru.AddFirst(new Entry(key, img));
                    while (_lru.Count > _capacity) { var last = _lru.Last!; _lru.RemoveLast(); _map.Remove(last.Value.Key); }
                }
            }
            return img;
        }
        finally { _decoders.Release(); }
    }

    public void Clear() { lock (_gate) { _map.Clear(); _lru.Clear(); } }

    /// <summary>Path plus size and last-write time, so an image that was replaced on disk gets a fresh thumbnail automatically.</summary>
    private static string? KeyFor(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return ScreenshotPaths.Normalize(path).ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
        }
        catch { return null; }
    }

    private static BitmapSource? Decode(string path, int width)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;               // read everything now, so the stream can be closed and the file is not locked
            bmp.DecodePixelWidth = width;                             // decode small: the full-size picture is never held for a card
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();                                             // frozen images can be used from any thread
            return bmp;
        }
        catch { return null; }                                        // corrupted, unreadable or being replaced
    }
}
