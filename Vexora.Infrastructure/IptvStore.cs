using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Persists iptv-catalog.json: atomic writes, backup recovery, and one change at a time.</summary>
public sealed class IptvStore
{
    public const string FileName = "iptv-catalog.json";
    public const int FormatVersion = 1;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UrlVault _vault;
    private IptvCatalog? _catalog;
    private bool _readOnly;

    public IptvStore(string directory, UrlVault? vault = null)
    {
        _path = Path.Combine(directory, FileName);
        _vault = vault ?? UrlVault.Default;
    }

    /// <summary>Why the last change could not be written to disk, or null.</summary>
    public string? SaveError { get; private set; }

    private IptvCatalog Load()
    {
        if (_catalog != null) return _catalog;
        var cat = new IptvCatalog();
        _vault.Migrate(_path);
        using var doc = SafeJsonFile.ReadFirstValid(_path, _vault);
        if (doc?.RootElement is { ValueKind: JsonValueKind.Object } root)
        {
            // A newer VEXORA wrote this file: show what can be read, but never overwrite it.
            _readOnly = root.TryGetProperty("Version", out var v) && v.TryGetInt32(out var n) && n > FormatVersion;
            int skipped = 0, total = 0;
            foreach (var pe in Array(root, "Playlists").Take(IptvCatalog.MaxPlaylists))
            {
                try
                {
                    var p = new IptvPlaylist
                    {
                        Id = Text(pe, "Id") ?? Guid.NewGuid().ToString("N"), Name = Text(pe, "Name") ?? "Playlist", FilePath = Text(pe, "FilePath") ?? "",
                        ImportedUtc = Date(pe, "ImportedUtc"), LastImportUtc = Date(pe, "LastImportUtc"),
                    };
                    foreach (var ce in Array(pe, "Channels"))
                    {
                        if (total >= IptvCatalog.MaxTotalChannels) break;
                        try
                        {
                            var c = ce.Deserialize<IptvChannel>()!;
                            if (string.IsNullOrWhiteSpace(c.Url) || (c.Url.Contains("://") && !MediaSource.IsNetwork(c.Url))) { skipped++; continue; }
                            c.Id = string.IsNullOrEmpty(c.Id) ? Guid.NewGuid().ToString("N") : c.Id;
                            c.PlaylistId = p.Id; c.Title ??= "Channel"; c.Tags = IptvCatalog.CleanTags(c.Tags);
                            p.Channels.Add(c); total++;
                        }
                        catch { skipped++; }
                    }
                    p.ChannelCount = p.Channels.Count(c => !c.Hidden);
                    cat.Playlists.Add(p);
                }
                catch { skipped++; }
            }
            if (skipped > 0) { try { File.Copy(_path, _path + ".corrupt", true); } catch { } _vault.Migrate(_path); }
        }
        return _catalog = cat;
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();
    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static DateTime Date(JsonElement e, string name) => DateTime.TryParse(Text(e, name), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : default;

    /// <summary>Runs a change under the lock and saves if anything changed. Return copies, never the live objects.</summary>
    public async Task<T> UpdateAsync<T>(Func<IptvCatalog, T> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                var cat = Load();
                T result = change(cat);
                if (cat.Dirty)
                {
                    try
                    {
                        if (_readOnly) throw new IOException("The catalogue was saved by a newer VEXORA.");
                        await SafeJsonFile.WriteAtomicAsync(_path, _vault.Seal(JsonSerializer.Serialize(new { Version = FormatVersion, cat.Playlists }))).ConfigureAwait(false);
                        _vault.Migrate(_path);
                        cat.Dirty = false; SaveError = null;
                    }
                    catch (Exception ex) { SaveError = ex is IOException or UnauthorizedAccessException ? ex.Message : "The catalogue could not be saved."; }
                }
                return result;
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>A copy of every playlist and channel, safe to use on the UI thread.</summary>
    public Task<List<IptvPlaylist>> SnapshotAsync() => UpdateAsync(c => c.Playlists.Select(p => new IptvPlaylist
    {
        Id = p.Id, Name = p.Name, FilePath = p.FilePath, ImportedUtc = p.ImportedUtc, LastImportUtc = p.LastImportUtc,
        ChannelCount = p.ChannelCount, Channels = p.Channels.Select(x => x.Clone()).ToList(),
    }).ToList());

    /// <summary>Reads and parses a local playlist file, enforcing the size limit.</summary>
    public static Task<M3uParseResult> ReadFileAsync(string file) => Task.Run(() =>
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".m3u" or ".m3u8")) throw new InvalidOperationException("Choose an .m3u or .m3u8 file.");
        var info = new FileInfo(file);
        if (!info.Exists) throw new InvalidOperationException("The playlist file was not found.");
        if (info.Length > M3u.MaxFileBytes) throw new InvalidOperationException("The playlist is larger than 20 MB.");
        return M3u.ParsePlaylist(File.ReadAllText(file), info.DirectoryName ?? "");
    });
}
