using System.Text.Json.Serialization;
namespace Vexora.Core;

public record LibraryItem(string Path, string Name, bool IsVideo, long Size, DateTime? ModifiedUtc = null)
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

/// <summary>Where a running scan is: how many media files were found and which folder is being read.</summary>
public sealed record ScanProgress(int FilesFound, string? CurrentFolder);

/// <summary>What a finished scan found. <see cref="SkippedFolders"/> are configured folders that could not be read (missing, disconnected drive, no permission).</summary>
public sealed record ScanReport(List<LibraryItem> Items, IReadOnlyList<string> SkippedFolders);

public interface IMediaScanner
{
    Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct, ScanOptions? options = null);

    /// <summary>Like <see cref="ScanAsync"/> but also reports unreadable folders and the folder being scanned. Never modifies anything on disk.</summary>
    Task<ScanReport> ScanDetailedAsync(IEnumerable<string> folders, IProgress<ScanProgress>? progress, CancellationToken ct, ScanOptions? options = null);
}
