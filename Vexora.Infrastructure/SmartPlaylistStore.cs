using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Smart Playlist definitions in smart-playlists.json, apart from playlists.json so neither can overwrite the other.
/// Atomic writes with a .bak copy. A damaged entry is skipped and the original file is kept aside as .corrupt.
/// </summary>
public sealed class SmartPlaylistStore
{
    public const string FileName = "smart-playlists.json";
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SmartPlaylistStore(string directory) => _path = Path.Combine(directory, FileName);

    public async Task<List<SmartPlaylist>> LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var list = new List<SmartPlaylist>();
                using var doc = SafeJsonFile.ReadFirstValid(_path);
                if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
                bool skipped = false;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var el in items.EnumerateArray())
                {
                    if (list.Count >= SmartRules.MaxPlaylists) { skipped = true; break; }
                    try
                    {
                        var p = el.Deserialize<SmartPlaylist>(Opt)?.Sanitize();
                        if (p == null) { skipped = true; continue; }
                        if (!ids.Add(p.Id)) { p.Id = Guid.NewGuid().ToString("N"); ids.Add(p.Id); }
                        list.Add(p);
                    }
                    catch { skipped = true; }
                }
                if (skipped) { try { File.Copy(_path, _path + ".corrupt", true); } catch { } }
                return list;
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Saves the definitions. Returns false if the file could not be written.</summary>
    public async Task<bool> SaveAsync(IEnumerable<SmartPlaylist> playlists)
    {
        var json = JsonSerializer.Serialize(new { Version = 1, Items = playlists.Select(p => p.Copy()).ToList() }, Opt);   // copied on the caller's thread
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await SafeJsonFile.WriteAtomicAsync(_path, json).ConfigureAwait(false); return true; }
        catch { return false; }
        finally { _gate.Release(); }
    }
}
