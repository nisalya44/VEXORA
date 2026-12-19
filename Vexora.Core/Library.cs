using System.Text.Json.Serialization;
namespace Vexora.Core;

public record LibraryItem(string Path, string Name, bool IsVideo, long Size)
{
    public string Kind => IsVideo ? "Video" : "Audio";
}

public class RecentEntry
{
    public string Path { get; set; } = "";
    public DateTime LastOpened { get; set; }
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(Path);
}

public interface ILibraryStore
{
    /// <summary>Folder that holds settings.json, library.json, recent.json and playlists.json.</summary>
    string DataDirectory { get; }
    Task<List<string>> LoadFoldersAsync();
    Task SaveFoldersAsync(IEnumerable<string> folders);
    Task<List<RecentEntry>> LoadRecentAsync();
    Task SaveRecentAsync(IEnumerable<RecentEntry> recent);
    Task<PlaylistState> LoadPlaylistsAsync();
    Task SavePlaylistsAsync(PlaylistState state);
    Task<AppSettings> LoadSettingsAsync();
    Task SaveSettingsAsync(AppSettings settings);
}

/// <summary>How a library scan behaves. The defaults match the behaviour before Phase 2E, except hidden files are now skipped unless asked for.</summary>
public sealed record ScanOptions(bool IncludeSubfolders = true, bool IncludeHidden = false, bool ExtendedFormats = false);

public interface IMediaScanner
{
    Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct, ScanOptions? options = null);
}
