using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

public partial class LibraryViewModel : ObservableObject
{
    private readonly ILibraryStore _store;
    private readonly IMediaScanner _scanner;
    private readonly SettingsService _settings;
    private List<LibraryItem> _all = new();
    private CancellationTokenSource? _cts;

    public ObservableCollection<string> Folders { get; } = new();
    public ObservableCollection<RecentEntry> Recent { get; } = new();

    [ObservableProperty] private IReadOnlyList<LibraryItem> items = Array.Empty<LibraryItem>();
    [ObservableProperty] private string search = "";
    [ObservableProperty] private int filter;   // 0 all, 1 video, 2 audio
    [ObservableProperty] private int sort;     // 0 A-Z, 1 Z-A
    [ObservableProperty] private bool isScanning;
    [ObservableProperty] private string info = "Add a folder to build your library";

    public LibraryViewModel(ILibraryStore store, IMediaScanner scanner, SettingsService settings)
    {
        _store = store; _scanner = scanner; _settings = settings;
        Filter = settings.Current.Library.DefaultFilter;      // defaults from Preferences > Library
        Sort = settings.Current.Library.DefaultSort;
        _appliedFilter = Filter; _appliedSort = Sort;
        _lastScan = CurrentScanOptions;
        settings.Changed += OnSettingsChanged;
    }

    private ScanOptions _lastScan = new();
    private int _appliedFilter, _appliedSort;

    private void OnSettingsChanged(string section)
    {
        if (section != "Library" && section != SettingsService.All) return;
        var l = _settings.Current.Library;
        // A changed default is shown straight away; unrelated Library options never override the filter or sort chosen in the tab.
        if (l.DefaultFilter != _appliedFilter) Filter = l.DefaultFilter;
        if (l.DefaultSort != _appliedSort) Sort = l.DefaultSort;
        _appliedFilter = l.DefaultFilter; _appliedSort = l.DefaultSort;
        // Different scan rules only matter for the next scan. Nothing is scanned automatically; tell the user instead.
        if (!IsScanning && Folders.Count > 0 && CurrentScanOptions != _lastScan) Info = "Scan settings changed - press Refresh to apply them";
    }

    public ScanOptions CurrentScanOptions
    {
        get { var l = _settings.Current.Library; return new ScanOptions(l.IncludeSubfolders, l.IncludeHiddenFiles, l.IncludeExtendedFormats); }
    }

    partial void OnSearchChanged(string value) => Apply();
    partial void OnFilterChanged(int value) => Apply();
    partial void OnSortChanged(int value) => Apply();

    public async Task LoadAsync()
    {
        foreach (var f in await _store.LoadFoldersAsync()) Folders.Add(f);
        foreach (var r in (await _store.LoadRecentAsync()).Where(r => !string.IsNullOrEmpty(r.Path)).OrderByDescending(r => r.LastOpened).Take(100)) Recent.Add(r);
        // Folders are only scanned at startup if the user wants that (it is the only automatic scan, and it never touches anything but the configured folders).
        if (_settings.Current.Library.AutoRescanAtStartup) await RescanAsync();
        else Info = Folders.Count == 0 ? "Add a folder to build your library" : "Press Refresh to scan your library folders";
    }

    private void Apply()
    {
        var q = _all.AsEnumerable();
        if (Filter == 1) q = q.Where(i => i.IsVideo); else if (Filter == 2) q = q.Where(i => !i.IsVideo);
        if (Search.Length > 0) q = q.Where(i => i.Name.Contains(Search, StringComparison.OrdinalIgnoreCase));
        q = Sort == 0 ? q.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase) : q.OrderByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase);
        Items = q.ToList();
        if (!IsScanning)
            Info = Folders.Count == 0 ? "Add a folder to build your library" : $"{Items.Count:N0} of {_all.Count:N0} files";
    }

    [RelayCommand]
    public async Task RescanAsync()
    {
        if (IsScanning) return; // never run two scans at once
        if (Folders.Count == 0) { _all = new(); Apply(); return; }
        IsScanning = true;
        _lastScan = CurrentScanOptions;
        _cts = new CancellationTokenSource();
        Info = "Scanning...";
        try { _all = await _scanner.ScanAsync(Folders.ToList(), new Progress<int>(n => Info = $"Scanning... {n:N0} files"), _cts.Token, CurrentScanOptions); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Info = "Scan failed: " + ex.Message; }
        finally { IsScanning = false; _cts.Dispose(); _cts = null; }
        Apply();
    }

    [RelayCommand] private void CancelScan() => _cts?.Cancel();

    private async Task StopScanAsync() { _cts?.Cancel(); while (IsScanning) await Task.Delay(30); }

    public async Task AddFolderAsync(string path)
    {
        if (Folders.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase))) return;
        await StopScanAsync();
        Folders.Add(path);
        await _store.SaveFoldersAsync(Folders);
        await RescanAsync();
    }

    /// <summary>Removes every folder from the library list (files on disk are never touched).</summary>
    public async Task RemoveAllFoldersAsync()
    {
        await StopScanAsync();
        Folders.Clear();
        await _store.SaveFoldersAsync(Folders);
        await RescanAsync();
    }

    public async Task RemoveFolderAsync(string path)   // only removes the library entry, never files
    {
        await StopScanAsync();
        Folders.Remove(path);
        await _store.SaveFoldersAsync(Folders);
        await RescanAsync();
    }

    public void Record(string path)
    {
        var old = Recent.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        if (old != null) Recent.Remove(old);
        Recent.Insert(0, new RecentEntry { Path = path, LastOpened = DateTime.Now });
        while (Recent.Count > 100) Recent.RemoveAt(Recent.Count - 1);
        SaveRecent();
    }

    public void RemoveRecent(RecentEntry e) { Recent.Remove(e); SaveRecent(); }
    public void ClearRecent() { Recent.Clear(); SaveRecent(); }
    private void SaveRecent() => _ = _store.SaveRecentAsync(Recent.ToList());
}
