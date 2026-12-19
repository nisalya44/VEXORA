namespace Vexora.App;

/// <summary>What the Preferences window may ask the main window to do. Keeps the window free of references to playlists, library and player.</summary>
public sealed class PreferencesActions
{
    public Func<int> RecentCount { get; init; } = () => 0;
    public Func<int> LibraryFolderCount { get; init; } = () => 0;
    public Action ClearRecentHistory { get; init; } = () => { };
    public Func<Task> RemoveAllLibraryFolders { get; init; } = () => Task.CompletedTask;
    public Action ClearResumePositions { get; init; } = () => { };
    public Action SavePlaylistsNow { get; init; } = () => { };
}
