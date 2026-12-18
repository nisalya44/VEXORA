using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>JSON persistence in %LocalAppData%\VEXORA. Writes go to a temp file first, then replace.</summary>
public sealed class JsonLibraryStore : ILibraryStore
{
    private readonly string _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VEXORA");
    private readonly SemaphoreSlim _lock = new(1);
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    private async Task<T> ReadAsync<T>(string file) where T : new()
    {
        var p = Path.Combine(_dir, file);
        foreach (var candidate in new[] { p, p + ".bak" }) // fall back to the last good copy if the main file is damaged
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                await using var s = File.OpenRead(candidate);
                var data = await JsonSerializer.DeserializeAsync<T>(s, Opt);
                if (data != null) return data;
            }
            catch { /* corrupted file: try the backup */ }
        }
        return new T();
    }

    private async Task WriteAsync<T>(string file, T data)
    {
        await _lock.WaitAsync();
        try
        {
            Directory.CreateDirectory(_dir);
            var p = Path.Combine(_dir, file);
            var tmp = p + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(data, Opt));
            if (File.Exists(p)) File.Copy(p, p + ".bak", true); // keep the previous good version
            File.Move(tmp, p, true);
        }
        catch { /* best effort: never crash the player over history */ }
        finally { _lock.Release(); }
    }

    public Task<List<string>> LoadFoldersAsync() => ReadAsync<List<string>>("library.json");
    public Task SaveFoldersAsync(IEnumerable<string> folders) => WriteAsync("library.json", folders.ToList());
    public Task<List<RecentEntry>> LoadRecentAsync() => ReadAsync<List<RecentEntry>>("recent.json");
    public Task SaveRecentAsync(IEnumerable<RecentEntry> recent) => WriteAsync("recent.json", recent.ToList());
    public Task<PlaylistState> LoadPlaylistsAsync() => ReadAsync<PlaylistState>("playlists.json");
    public Task SavePlaylistsAsync(PlaylistState state) => WriteAsync("playlists.json", state);
    public async Task<AppSettings> LoadSettingsAsync() => (await ReadAsync<AppSettings>("settings.json")).Sanitize();
    public Task SaveSettingsAsync(AppSettings settings) => WriteAsync("settings.json", settings);
}

public sealed class MediaScanner : IMediaScanner
{
    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg", ".flv" };
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac", ".wma", ".opus" };

    public Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct) =>
        Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<LibraryItem>();
            var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
            foreach (var dir in folders)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opt))
                    {
                        ct.ThrowIfCancellationRequested();
                        bool v = Video.Contains(f.Extension);
                        if (!v && !Audio.Contains(f.Extension)) continue;
                        if (!seen.Add(f.FullName)) continue;
                        list.Add(new LibraryItem(f.FullName, f.Name, v, f.Length));
                        if (list.Count % 200 == 0) progress?.Report(list.Count);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* inaccessible folder: skip it */ }
            }
            progress?.Report(list.Count);
            return list;
        }, ct);
}
