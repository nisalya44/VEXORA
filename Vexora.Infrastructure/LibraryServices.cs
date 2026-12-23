using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>JSON persistence in %LocalAppData%\VEXORA. Writes go to a temp file first, then replace.</summary>
public sealed class JsonLibraryStore : ILibraryStore
{
    private readonly string _dir;
    private readonly UrlVault _vault;

    public JsonLibraryStore(string? directory = null, UrlVault? vault = null)
    {
        _dir = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VEXORA");
        _vault = vault ?? UrlVault.Default;
    }

    /// <summary>The files that can hold network addresses.</summary>
    private static bool Sensitive(string file) => file is "playlists.json" or "recent.json";

    public string DataDirectory => _dir;
    private readonly SemaphoreSlim _lock = new(1);
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    private async Task<T> ReadAsync<T>(string file) where T : new()
    {
        var p = Path.Combine(_dir, file);
        if (Sensitive(file))
        {
            await _lock.WaitAsync();
            try { _vault.Migrate(p); }
            finally { _lock.Release(); }
        }
        foreach (var candidate in new[] { p, p + ".bak" }) // fall back to the last good copy if the main file is damaged
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var json = await File.ReadAllTextAsync(candidate);
                var data = JsonSerializer.Deserialize<T>(Sensitive(file) ? _vault.Open(json) : json, Opt);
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
            var json = JsonSerializer.Serialize(data, Opt);
            await File.WriteAllTextAsync(tmp, Sensitive(file) ? _vault.Seal(json) : json);
            if (File.Exists(p) && IsValidJson(p)) File.Copy(p, p + ".bak", true); // keep the previous good version, but never replace it with a damaged file
            File.Move(tmp, p, true);
            if (Sensitive(file)) _vault.Migrate(p);      // a plain copy that could not be converted earlier
        }
        catch { /* best effort: never crash the player over history */ }
        finally { _lock.Release(); }
    }

    private static bool IsValidJson(string path)
    {
        try { using var s = File.OpenRead(path); using var d = JsonDocument.Parse(s); return true; }
        catch { return false; }
    }

    public Task<List<string>> LoadFoldersAsync() => ReadAsync<List<string>>("library.json");
    public Task SaveFoldersAsync(IEnumerable<string> folders) => WriteAsync("library.json", folders.ToList());
    public Task<List<RecentEntry>> LoadRecentAsync() => ReadAsync<List<RecentEntry>>("recent.json");
    public Task SaveRecentAsync(IEnumerable<RecentEntry> recent) => WriteAsync("recent.json", recent.ToList());
    public Task<PlaylistState> LoadPlaylistsAsync() => ReadAsync<PlaylistState>("playlists.json");
    public Task SavePlaylistsAsync(PlaylistState state) => WriteAsync("playlists.json", state);
    /// <summary>
    /// Loads settings.json section by section: a value of the wrong type only resets the section it is in, not the whole file.
    /// If the main file is unreadable the last good backup is tried, then plain defaults. Phase 2D files (no version, no new sections) load as-is.
    /// </summary>
    public async Task<AppSettings> LoadSettingsAsync()
    {
        var p = Path.Combine(_dir, "settings.json");
        foreach (var candidate in new[] { p, p + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var json = await File.ReadAllTextAsync(candidate);
                return ParseSettings(json).Sanitize();
            }
            catch { /* unreadable or not a JSON object: try the next copy */ }
        }
        return new AppSettings().Sanitize();
    }

    /// <summary>Parses a settings document property by property. Throws only if the text is not a JSON object at all.</summary>
    public static AppSettings ParseSettings(string json)
    {
        var result = new AppSettings();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("settings root is not an object");
        foreach (var prop in typeof(AppSettings).GetProperties())
        {
            if (!prop.CanWrite || !prop.CanRead) continue;
            if (!doc.RootElement.TryGetProperty(prop.Name, out var el)) continue;   // missing: keep the default
            try
            {
                var value = el.Deserialize(prop.PropertyType, Opt);
                if (value != null || el.ValueKind == JsonValueKind.Null && Nullable.GetUnderlyingType(prop.PropertyType) != null || prop.PropertyType == typeof(string))
                    prop.SetValue(result, value);
            }
            catch { /* this section is damaged: it keeps its defaults */ }
        }
        return result;
    }
    public Task SaveSettingsAsync(AppSettings settings) => WriteAsync("settings.json", settings);
}

public sealed class MediaScanner : IMediaScanner
{
    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg", ".flv" };
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac", ".wma", ".opus" };

    // Less common formats that LibVLC plays; only scanned when "include additional formats" is switched on.
    private static readonly HashSet<string> ExtraVideo = new(StringComparer.OrdinalIgnoreCase)
        { ".ts", ".m2ts", ".mts", ".3gp", ".ogv", ".vob", ".divx", ".asf" };
    private static readonly HashSet<string> ExtraAudio = new(StringComparer.OrdinalIgnoreCase)
        { ".mka", ".aiff", ".aif", ".ape", ".wv", ".mpc", ".ac3", ".dts" };

    /// <summary>The one rule for which files belong in the library; the scanner and the folder monitor both use it.</summary>
    public static bool IsMediaFile(string path, ScanOptions options) => IsMedia(Path.GetExtension(path), options, out _);

    private static bool IsMedia(string extension, ScanOptions o, out bool video)
    {
        video = Video.Contains(extension) || (o.ExtendedFormats && ExtraVideo.Contains(extension));
        return video || Audio.Contains(extension) || (o.ExtendedFormats && ExtraAudio.Contains(extension));
    }

    public async Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct, ScanOptions? options = null)
    {
        var report = await ScanDetailedAsync(folders, progress == null ? null : new Progress<ScanProgress>(p => progress.Report(p.FilesFound)), ct, options).ConfigureAwait(false);
        return report.Items;
    }

    /// <summary>Reads folders only (never writes, renames or deletes). A cancelled scan throws and returns nothing, so the caller keeps its previous results.</summary>
    public Task<ScanReport> ScanDetailedAsync(IEnumerable<string> folders, IProgress<ScanProgress>? progress, CancellationToken ct, ScanOptions? options = null) =>
        Task.Run(() =>
        {
            var o = options ?? new ScanOptions();
            var seen = new HashSet<string>(LibraryRules.PathComparer);       // the same file reached through two folders (or two spellings of a path) is listed once
            var list = new List<LibraryItem>();
            var skipped = new List<string>();
            var skip = o.IncludeHidden ? FileAttributes.System : FileAttributes.System | FileAttributes.Hidden;
            var opt = new EnumerationOptions { RecurseSubdirectories = o.IncludeSubfolders, IgnoreInaccessible = true, AttributesToSkip = skip };
            foreach (var dir in folders.Select(LibraryRules.Key).Where(d => d.Length > 0).Distinct(LibraryRules.PathComparer))
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) { skipped.Add(dir); continue; }
                progress?.Report(new ScanProgress(list.Count, dir));
                try
                {
                    foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opt))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!IsMedia(f.Extension, o, out bool v)) continue;
                        if (!seen.Add(LibraryRules.Key(f.FullName))) continue;
                        DateTime? modified = f.LastWriteTimeUtc.Year < 1700 ? null : f.LastWriteTimeUtc;
                        list.Add(new LibraryItem(f.FullName, f.Name, v, f.Length, modified));
                        if (list.Count % 200 == 0) progress?.Report(new ScanProgress(list.Count, dir));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { skipped.Add(dir); }                      // inaccessible folder: reported, not fatal
            }
            progress?.Report(new ScanProgress(list.Count, null));
            return new ScanReport(list, skipped);
        }, ct);
}
