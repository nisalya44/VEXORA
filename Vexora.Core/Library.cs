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
    Task<List<string>> LoadFoldersAsync();
    Task SaveFoldersAsync(IEnumerable<string> folders);
    Task<List<RecentEntry>> LoadRecentAsync();
    Task SaveRecentAsync(IEnumerable<RecentEntry> recent);
    Task<PlaylistState> LoadPlaylistsAsync();
    Task SavePlaylistsAsync(PlaylistState state);
    Task<AppSettings> LoadSettingsAsync();
    Task SaveSettingsAsync(AppSettings settings);
}

public interface IMediaScanner
{
    Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct);
}
