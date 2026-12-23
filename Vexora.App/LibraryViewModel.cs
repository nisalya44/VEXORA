using System.IO;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>One line of the library list: either a media row or a group header. Grid view only uses the rows.</summary>
public sealed class LibraryEntry
{
    public LibraryRow? Row { get; init; }
    public string? Header { get; init; }
    public int Count { get; init; }
    public bool IsHeader => Row == null;
    public string HeaderText => Count > 0 ? $"{Header}  ({Count:N0})" : Header ?? "";
}

/// <summary>A label/value pair in the details panel.</summary>
public sealed record DetailLine(string Label, string Value);
public sealed record DetailSection(string Title, IReadOnlyList<DetailLine> Lines);

/// <summary>
/// The Library tab. The catalog and its files live in <see cref="JsonLibraryItemStore"/>; this class only coordinates scanning, the query
/// (search, filter, sort, group), the selection details and the user's edits. Heavy work (building rows, filtering, sorting) runs on a worker thread,
/// typing is debounced, and a newer request always replaces an older one.
/// </summary>
public partial class LibraryViewModel : ObservableObject
{
    public const string AllFormats = "All formats";

    private readonly ILibraryStore _store;
    private readonly JsonLibraryItemStore _items;
    private readonly LibraryIndexer _indexer;
    private readonly SettingsService _settings;
    private readonly MediaSummaryCache _summaries;
    private readonly JsonMediaSummaryStore _summaryStore;
    private readonly Func<MediaInspectionService> _inspection;

    private List<LibraryItemRecord> _records = new();
    private IReadOnlyList<LibraryRow> _rows = Array.Empty<LibraryRow>();
    private CancellationTokenSource? _refreshCts, _detailsCts, _saveCacheCts;
    private readonly ScanCoordinator _scans;
    private readonly LibraryFolderMonitor _monitor = new();
    private readonly System.Windows.Threading.Dispatcher _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private bool _monitoring, _changesWaiting, _closed;
    private string? _notice;                       // the last result, kept until the user changes the view
    private string _scanWarning = "", _monitorWarning = "";
    private int _savedCacheRevision;
    private int _applyDepth;
    private bool _everLoaded;

    public ObservableCollection<string> Folders { get; } = new();
    public ObservableCollection<RecentEntry> Recent { get; } = new();
    public ObservableCollection<string> FormatOptions { get; } = new() { AllFormats };

    // ---- what the list shows ----
    [ObservableProperty] private IReadOnlyList<LibraryEntry> entries = Array.Empty<LibraryEntry>();
    [ObservableProperty] private IReadOnlyList<LibraryEntry> cards = Array.Empty<LibraryEntry>();
    [ObservableProperty] private string search = "";
    [ObservableProperty] private int filter;                 // LibraryScope
    [ObservableProperty] private int sort;                   // LibrarySort
    [ObservableProperty] private int grouping;               // LibraryGrouping
    [ObservableProperty] private string selectedFormat = AllFormats;
    [ObservableProperty] private int viewMode;               // 0 list, 1 grid
    [ObservableProperty] private bool showDetails = true;
    [ObservableProperty] private bool isScanning;
    [ObservableProperty] private string info = "Add a folder to build your library";
    [ObservableProperty] private string summaryText = "";
    [ObservableProperty] private string stateText = "";
    [ObservableProperty] private bool hasState;
    [ObservableProperty] private string scanText = "";
    [ObservableProperty] private string warningText = "";
    [ObservableProperty] private bool hasWarning;
    [ObservableProperty] private int missingCount;
    [ObservableProperty] private int removedCount;

    // ---- details of the selection ----
    [ObservableProperty] private IReadOnlyList<DetailSection> detailSections = Array.Empty<DetailSection>();
    [ObservableProperty] private string detailTitle = "Details";
    [ObservableProperty] private string detailStatus = "Select a file to see its details";
    [ObservableProperty] private bool detailLoading;

    /// <summary>Raised on the UI thread just before / after the lists are replaced, so the window can keep scroll position and selection.</summary>
    public event Action? ViewUpdating, ViewUpdated;
    /// <summary>Every library file, raised whenever the rows are rebuilt (scans, user edits, newly read details, history).</summary>
    public event Action<IReadOnlyList<LibraryRow>>? RowsPublished;
    /// <summary>True when something outside the Library tab depends on the play history.</summary>
    public Func<bool> HistoryMatters { get; set; } = () => false;

    public LibraryViewModel(ILibraryStore store, IMediaScanner scanner, SettingsService settings, Func<MediaInspectionService> inspection)
    {
        _store = store; _settings = settings; _inspection = inspection;
        _items = new JsonLibraryItemStore(store.DataDirectory);
        _indexer = new LibraryIndexer(scanner, _items);
        _summaries = new MediaSummaryCache();
        _summaryStore = new JsonMediaSummaryStore(store.DataDirectory);
        var l = settings.Current.Library;
        Filter = l.DefaultFilter;                      // defaults from Preferences > Library
        Sort = l.DefaultSort;
        ViewMode = l.ViewMode;
        _appliedFilter = Filter; _appliedSort = Sort;
        _lastScan = CurrentScanOptions;
        _scans = new ScanCoordinator(ScanOnceAsync);
        _monitoring = l.MonitorFolderChanges;
        _monitor.Changed += () => OnUi(OnFoldersChanged);
        _monitor.StatusChanged += s => OnUi(() => ShowMonitorStatus(s));
        settings.Changed += OnSettingsChanged;
    }

    // ------------------------------------------------------------------ folder monitoring

    private void OnUi(Action action)
    {
        _ui.BeginInvoke(new Action(() => { if (!_closed) action(); }));
    }

    /// <summary>Makes the watchers match the settings and the folder list.</summary>
    private Task SyncMonitorAsync() => _monitor.ConfigureAsync(_monitoring && _everLoaded ? Folders.ToList() : new List<string>(), CurrentScanOptions);

    private void OnFoldersChanged()
    {
        if (!_monitoring || Folders.Count == 0) return;
        _changesWaiting = true;
        Info = "Changes detected - updating library...";
        _ = _scans.RequestAsync();
    }

    private void ShowMonitorStatus(MonitorStatus s)
    {
        if (!_monitoring) return;
        int n = s.Unavailable.Count;
        _monitorWarning = n == 0 ? "" : (n == 1 ? "A monitored folder is unavailable: " : $"{n} monitored folders are unavailable: ") + string.Join(", ", s.Unavailable);
        ShowWarnings();
        if (s.Watching > 0 && !IsScanning) Info = _notice = $"Monitoring {s.Watching} library folder{(s.Watching == 1 ? "" : "s")}.";
    }

    private void ShowWarnings()
    {
        WarningText = string.Join("\n", new[] { _monitorWarning, _scanWarning }.Where(w => w.Length > 0));
        HasWarning = WarningText.Length > 0;
    }

    private async Task ApplyMonitorSettingAsync(bool turnedOn, bool turnedOff)
    {
        if (turnedOff)
        {
            _monitor.CancelPending(); _scans.ClearPending(); _changesWaiting = false;
            _monitorWarning = ""; ShowWarnings();
            Info = _notice = "Folder monitoring is disabled.";
        }
        await SyncMonitorAsync();
        if (turnedOn && _everLoaded && Folders.Count > 0) await _scans.RequestAsync();      // catch up once
    }

    /// <summary>Stops every watcher and any running scan. Called when the main window has closed.</summary>
    public void Shutdown()
    {
        _closed = true;
        _settings.Changed -= OnSettingsChanged;
        _monitor.Dispose();
        _scans.ClearPending(); _scans.Cancel();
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
        if (l.ViewMode != ViewMode) ViewMode = l.ViewMode;
        bool was = _monitoring; _monitoring = l.MonitorFolderChanges;
        _ = ApplyMonitorSettingAsync(!was && _monitoring, was && !_monitoring);
        // Different scan rules only matter for the next scan. Nothing is scanned automatically; tell the user instead.
        if (!IsScanning && Folders.Count > 0 && CurrentScanOptions != _lastScan) Info = "Scan settings changed - press Refresh to apply them";
    }

    public ScanOptions CurrentScanOptions
    {
        get { var l = _settings.Current.Library; return new ScanOptions(l.IncludeSubfolders, l.IncludeHiddenFiles, l.IncludeExtendedFormats); }
    }

    /// <summary>The user's choice for missing files (Preferences > Library): only "remove" hides them from the library; ask and status keep them visible with a Missing badge.</summary>
    private bool HideMissing => _settings.Current.Library.MissingFileBehavior == LibrarySettings.MissingRemove;

    partial void OnSearchChanged(string value) { _notice = null; RequestRefresh(180); }
    partial void OnFilterChanged(int value) { _notice = null; RequestRefresh(); }
    partial void OnSortChanged(int value) => RequestRefresh();
    partial void OnGroupingChanged(int value) => RequestRefresh();
    partial void OnSelectedFormatChanged(string value) { if (_applyDepth == 0) RequestRefresh(); }
    partial void OnViewModeChanged(int value)
    {
        var l = _settings.Current.Library;
        if (l.ViewMode == value) return;
        l.ViewMode = value;
        _settings.Notify("Library");
    }

    // ------------------------------------------------------------------ loading

    public async Task LoadAsync()
    {
        foreach (var f in await _store.LoadFoldersAsync()) Folders.Add(f);
        foreach (var r in (await _store.LoadRecentAsync()).Where(r => !string.IsNullOrEmpty(r.Path)).OrderByDescending(r => r.LastOpened).Take(100)) Recent.Add(r);
        _summaries.Load(await _summaryStore.LoadAsync());
        _savedCacheRevision = _summaries.Revision;
        var known = await _items.UpdateAsync(c => (Records: c.Snapshot(true), Excluded: c.ExcludedCount));
        _records = known.Records; _removedKnown = known.Excluded;   // the last known library appears at once, before any scan
        _everLoaded = true;
        RequestRefresh();
        await SyncMonitorAsync();                                   // watch first, so changes made during the startup scan are not lost
        // Folders are only scanned at startup if the user wants that (it is the only automatic scan, and it never touches anything but the configured folders).
        if (_settings.Current.Library.AutoRescanAtStartup) await RescanAsync();
        else Info = Folders.Count == 0 ? "Add a folder to build your library" : "Press Refresh to scan your library folders";
    }

    // ------------------------------------------------------------------ query pipeline

    private LibraryQuery BuildQuery() => new(
        Search, Enum.IsDefined((LibraryScope)Filter) ? (LibraryScope)Filter : LibraryScope.All,
        SelectedFormat == AllFormats ? null : SelectedFormat,
        Enum.IsDefined((LibrarySort)Sort) ? (LibrarySort)Sort : LibrarySort.NameAsc,
        Enum.IsDefined((LibraryGrouping)Grouping) ? (LibraryGrouping)Grouping : LibraryGrouping.None);

    /// <summary>Rebuilds the visible list (debounced). A newer request cancels the one in flight, so typing never queues up work.</summary>
    public void RequestRefresh(int delayMs = 0)
    {
        _refreshCts?.Cancel();
        var cts = _refreshCts = new CancellationTokenSource();
        _ = RunRefreshAsync(delayMs, cts);
    }

    private async Task RunRefreshAsync(int delayMs, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            var records = _records;
            var played = LibraryViewBuilder.PlayedFrom(Recent.ToList());
            var query = BuildQuery();
            var result = await Task.Run(() =>
            {
                var rows = LibraryViewBuilder.BuildRows(records, _summaries, played);
                ct.ThrowIfCancellationRequested();
                var groups = LibraryQueryEngine.Run(rows, query);
                ct.ThrowIfCancellationRequested();
                return (Rows: rows, Groups: groups, Counts: LibraryQueryEngine.Count(rows), Formats: LibraryQueryEngine.Formats(rows));
            }, ct);
            ct.ThrowIfCancellationRequested();
            Publish(result.Rows, result.Groups, result.Counts, result.Formats, query);
        }
        catch (OperationCanceledException) { /* a newer request took over */ }
        catch (Exception ex) { Info = "Could not update the library view: " + ex.Message; }
    }

    private void Publish(IReadOnlyList<LibraryRow> rows, List<LibraryGroup> groups, LibraryCounts counts, List<string> formats, LibraryQuery query)
    {
        var list = new List<LibraryEntry>(rows.Count + groups.Count);
        var cardList = new List<LibraryEntry>(rows.Count);
        foreach (var g in groups)
        {
            if (g.Header != null) list.Add(new LibraryEntry { Header = g.Header, Count = g.Rows.Count });
            foreach (var r in g.Rows) { var e = new LibraryEntry { Row = r }; list.Add(e); cardList.Add(e); }
        }

        ViewUpdating?.Invoke();
        _rows = rows;
        bool formatReset = false;
        _applyDepth++;
        try
        {
            // keep the format list stable unless the available formats really changed
            var wanted = new List<string> { AllFormats }; wanted.AddRange(formats);
            if (!FormatOptions.SequenceEqual(wanted))
            {
                string keep = SelectedFormat;
                FormatOptions.Clear(); foreach (var f in wanted) FormatOptions.Add(f);
                SelectedFormat = FormatOptions.Contains(keep, StringComparer.OrdinalIgnoreCase) ? FormatOptions.First(f => string.Equals(f, keep, StringComparison.OrdinalIgnoreCase)) : AllFormats;
                formatReset = !string.Equals(keep, SelectedFormat, StringComparison.OrdinalIgnoreCase);
            }
            Entries = list; Cards = cardList;
            MissingCount = counts.Missing;
            RemovedCount = _removedKnown;
            SummaryText = counts.Total == 0 ? "" : $"{counts.Total:N0} items  -  {counts.Video:N0} video  -  {counts.Audio:N0} audio" + (counts.Missing > 0 ? $"  -  {counts.Missing:N0} missing" : "");
            UpdateInfoAndState(counts.Total, cardList.Count, query);
        }
        finally { _applyDepth--; }
        ViewUpdated?.Invoke();
        RowsPublished?.Invoke(rows);
        if (formatReset) RequestRefresh();                       // the chosen format no longer exists: show everything again
    }

    private int _removedKnown;

    private void UpdateInfoAndState(int total, int shown, LibraryQuery query)
    {
        bool filtered = query.Search.Length > 0 || query.Scope != LibraryScope.All || query.Format != null;
        if (!IsScanning)
            Info = !filtered && _notice != null ? _notice
                 : Folders.Count == 0 && total == 0 ? "Add a folder to build your library"
                 : total == 0 ? "No media found yet"
                 : filtered ? $"{shown:N0} of {total:N0} files" : $"{total:N0} files";
        if (total == 0 && IsScanning) StateText = "Scanning your folders...";
        else if (total == 0 && Folders.Count == 0) StateText = "Your library is empty\nAdd a folder to start building it";
        else if (total == 0 && !_everScanned && !_everLoaded) StateText = "Loading...";
        else if (total == 0) StateText = _everScanned ? "No media files were found in your library folders" : "Press Refresh to scan your library folders";
        else if (shown == 0) StateText = query.Scope == LibraryScope.Missing ? "No missing files" : query.Scope == LibraryScope.Favorites ? "No favorites yet\nRight-click a file and choose Add to Favorites" : "Nothing matches your search or filters";
        else StateText = "";
        HasState = StateText.Length > 0;
    }

    private bool _everScanned;

    // ------------------------------------------------------------------ scanning

    /// <summary>Scans now. While a scan is already running this asks for one follow-up scan instead of starting a second one.</summary>
    [RelayCommand]
    public Task RescanAsync() => _closed ? Task.CompletedTask : _scans.RequestAsync();

    private async Task ScanOnceAsync(CancellationToken ct)
    {
        bool automatic = _changesWaiting; _changesWaiting = false;
        _monitor.CancelPending();                                // everything seen so far is covered by this scan
        IsScanning = true; _notice = null;
        _lastScan = CurrentScanOptions;
        ScanText = "Scanning..."; Info = automatic ? "Updating library..." : "Scanning...";
        RequestRefresh();
        try
        {
            var before = PresentPaths(_records);
            var progress = new Progress<ScanProgress>(p => ScanText = ScanLabel(p));
            var result = await _indexer.RescanAsync(Folders.ToList(), _lastScan, HideMissing, progress, ct);
            _records = result.Records; _removedKnown = result.Excluded;
            _everScanned = true;
            var warn = new List<string>();
            if (result.SkippedFolders.Count > 0) warn.Add($"{result.SkippedFolders.Count} folder{(result.SkippedFolders.Count == 1 ? "" : "s")} could not be read (missing, disconnected or no permission). Their files are shown as missing, nothing was removed.");
            if (result.Merge.Missing > 0 && result.SkippedFolders.Count == 0) warn.Add($"{result.Merge.Missing:N0} file{(result.Merge.Missing == 1 ? " is" : "s are")} no longer on disk. Open the Missing filter to review them.");
            _scanWarning = string.Join("\n", warn); ShowWarnings();
            before.ExceptWith(PresentPaths(_records));
            var parts = new List<string>();
            if (result.Merge.Added > 0) parts.Add($"{result.Merge.Added:N0} new");
            if (result.Merge.Updated > 0) parts.Add($"{result.Merge.Updated:N0} changed");
            if (before.Count > 0) parts.Add($"{before.Count:N0} no longer found");
            Info = _notice = (automatic ? "Library updated" : $"Scan finished: {result.Merge.Visible:N0} files")
                + (parts.Count > 0 ? (automatic ? ": " : ", ") + string.Join(", ", parts) : automatic ? ": no changes" : "");
        }
        catch (OperationCanceledException)                       // the stored library was not touched
        {
            Info = _notice = "Scan cancelled - showing the previous results";
            if (_monitoring && (automatic || _changesWaiting)) _monitor.RequestLater(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) { Info = _notice = "Scan failed: " + ex.Message; _scanWarning = "The scan failed, so the previous results are still shown. " + ex.Message; ShowWarnings(); }
        finally { IsScanning = false; ScanText = ""; }
        RequestRefresh();
    }

    private static HashSet<string> PresentPaths(IEnumerable<LibraryItemRecord> records) =>
        records.Where(r => r.State == LibraryItemState.Present).Select(r => r.Path).ToHashSet(LibraryRules.PathComparer);

    private static string ScanLabel(ScanProgress p)
    {
        if (p.CurrentFolder == null) return $"Scanning... {p.FilesFound:N0} files";
        string name = Path.GetFileName(p.CurrentFolder.TrimEnd('\\', '/'));
        return $"Scanning... {p.FilesFound:N0} files  -  {(name.Length > 0 ? name : p.CurrentFolder)}";
    }

    [RelayCommand] private void CancelScan() => _scans.Cancel();

    private Task StopScanAsync() => _scans.StopAsync();

    public async Task AddFolderAsync(string path)
    {
        string key = LibraryRules.Key(path);
        if (Folders.Any(f => string.Equals(LibraryRules.Key(f), key, StringComparison.OrdinalIgnoreCase))) return;
        await StopScanAsync();
        Folders.Add(path);
        await _store.SaveFoldersAsync(Folders);
        await SyncMonitorAsync();
        await RescanAsync();
    }

    /// <summary>Removes every folder from the library list (files on disk are never touched).</summary>
    public async Task RemoveAllFoldersAsync()
    {
        await StopScanAsync();
        Folders.Clear();
        await _store.SaveFoldersAsync(Folders);
        await SyncMonitorAsync();
        await RescanAsync();
    }

    public async Task RemoveFolderAsync(string path)   // only removes the library entry, never files
    {
        await StopScanAsync();
        Folders.Remove(path);
        await _store.SaveFoldersAsync(Folders);
        await SyncMonitorAsync();
        await RescanAsync();
    }

    // ------------------------------------------------------------------ history

    public void Record(string path)
    {
        if (MediaSource.IsNetwork(path)) return;          // Recent History is for local files; URLs can carry sign-in details
        var old = Recent.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        if (old != null) Recent.Remove(old);
        Recent.Insert(0, new RecentEntry { Path = path, LastOpened = DateTime.Now });
        while (Recent.Count > 100) Recent.RemoveAt(Recent.Count - 1);
        SaveRecent();
        // The list is rebuilt only when the play time can change what is shown, so playing a file never makes the list jump.
        if (Filter == (int)LibraryScope.RecentlyPlayed || Sort == (int)LibrarySort.LastPlayed || HistoryMatters()) RequestRefresh(400);
    }

    public void RemoveRecent(RecentEntry e) { Recent.Remove(e); SaveRecent(); AfterRecentChanged(); }
    public void ClearRecent() { Recent.Clear(); SaveRecent(); AfterRecentChanged(); }
    private void AfterRecentChanged() { if (_everLoaded) RequestRefresh(150); }
    private void SaveRecent() => _ = _store.SaveRecentAsync(Recent.ToList());

    // ------------------------------------------------------------------ user decisions (all go through the store, which serializes them)

    private async Task ChangeAsync(Func<LibraryCatalog, int> change)
    {
        try
        {
            var snap = await _items.UpdateAsync(c => { change(c); return (Records: c.Snapshot(true), Excluded: c.ExcludedCount); });
            _records = snap.Records; _removedKnown = snap.Excluded;
            RequestRefresh();
        }
        catch (Exception ex) { Info = "Could not save the change: " + ex.Message; }
    }

    /// <summary>Adds the files to favorites, or removes them if every one of them already is a favorite.</summary>
    public Task ToggleFavoriteAsync(IReadOnlyList<LibraryRow> rows)
    {
        if (rows.Count == 0) return Task.CompletedTask;
        bool makeFavorite = rows.Any(r => !r.Favorite);
        var paths = rows.Select(r => r.Path).ToList();
        return ChangeAsync(c => c.SetFavorite(paths, makeFavorite));
    }

    public Task SetTagsAsync(string path, IEnumerable<string> tags) { var t = tags.ToList(); return ChangeAsync(c => c.SetTags(path, t) ? 1 : 0); }
    public Task ChangeTagsAsync(IEnumerable<string> paths, IEnumerable<string> add, IEnumerable<string> remove) { var p = paths.ToList(); var a = add.ToList(); var r = remove.ToList(); return ChangeAsync(c => c.ChangeTags(p, a, r)); }
    public Task SetTitleAsync(string path, string? title) => ChangeAsync(c => c.SetTitle(path, title) ? 1 : 0);

    /// <summary>Takes the files out of the library. The files on disk are never touched and their favorites/tags/titles are kept.</summary>
    public Task RemoveFromLibraryAsync(IEnumerable<string> paths) { var p = paths.ToList(); return ChangeAsync(c => c.Exclude(p)); }
    public Task RestoreRemovedAsync() => ChangeAsync(c => c.RestoreExcluded());
    /// <summary>Explicit user action: takes every missing file out of the library (restorable). Files on disk are never touched.</summary>
    public Task RemoveMissingAsync() => ChangeAsync(c => c.Exclude(c.Snapshot(true).Where(r => r.State == LibraryItemState.Missing).Select(r => r.Path).ToList()));

    // ------------------------------------------------------------------ selection and details

    private IReadOnlyList<LibraryRow> _selection = Array.Empty<LibraryRow>();
    public IReadOnlyList<LibraryRow> Selection => _selection;

    /// <summary>Called by the window whenever the selection of the active list changes.</summary>
    public void SetSelection(IReadOnlyList<LibraryRow> rows)
    {
        if (_selection.Count == rows.Count && _selection.Zip(rows).All(p => p.First.Path == p.Second.Path && p.First.Size == p.Second.Size
                && p.First.ModifiedUtc == p.Second.ModifiedUtc && p.First.IsMissing == p.Second.IsMissing)) return;
        _selection = rows;
        _detailsCts?.Cancel();                                   // a stale read must never overwrite the details of the new selection
        if (rows.Count == 0) { DetailTitle = "Details"; DetailStatus = "Select a file to see its details"; DetailSections = Array.Empty<DetailSection>(); DetailLoading = false; return; }
        if (rows.Count > 1)
        {
            long size = rows.Sum(r => r.Size);
            DetailTitle = $"{rows.Count:N0} files selected";
            DetailStatus = $"{rows.Count(r => r.IsVideo):N0} video, {rows.Count(r => !r.IsVideo):N0} audio  -  {new SizeConverter().Convert(size, typeof(string), "", System.Globalization.CultureInfo.CurrentCulture)} in total";
            DetailSections = Array.Empty<DetailSection>(); DetailLoading = false; return;
        }
        var cts = _detailsCts = new CancellationTokenSource();
        _ = LoadDetailsAsync(rows[0], cts);
    }

    private async Task LoadDetailsAsync(LibraryRow row, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        DetailTitle = row.DisplayTitle;
        DetailSections = BuildSections(row, row.Summary);          // the facts already known show immediately
        if (row.IsMissing) { DetailStatus = "This file is missing - it was moved, renamed or deleted, or its drive is disconnected."; DetailLoading = false; return; }
        if (row.Summary != null) { DetailStatus = ""; DetailLoading = false; return; }
        DetailStatus = "Reading media details..."; DetailLoading = true;
        try
        {
            await Task.Delay(220, ct);                             // moving through the list with the arrow keys reads nothing until you stop
            var service = new LibraryMetadataService(_inspection(), _summaries);
            var d = await Task.Run(() => service.GetAsync(row.Path, ct), ct);
            ct.ThrowIfCancellationRequested();
            DetailSections = BuildSections(row, d.Summary);
            DetailStatus = d.Outcome switch
            {
                ParseOutcome.Done => d.Summary != null && !HasAnyMedia(d.Summary) ? "This file reported no extra media details." : "",
                ParseOutcome.NotAttempted => d.Message ?? "The file could not be read.",
                ParseOutcome.Timeout => "Reading this file took too long. Open Media Information to try again.",
                ParseOutcome.Canceled => "",
                _ => "Media details are not available for this file." + (string.IsNullOrEmpty(d.Message) ? "" : " " + d.Message),
            };
            if (d.Summary != null && !d.FromCache) { RequestRefresh(300); SaveCacheSoon(); }   // the duration can now be shown and sorted by
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { if (!ct.IsCancellationRequested) DetailStatus = "Could not read details: " + ex.Message; }
        finally { if (!ct.IsCancellationRequested) DetailLoading = false; }
    }

    private static bool HasAnyMedia(MediaSummary s) => s.DurationMs != null || s.Width != null || s.VideoCodec != null || s.AudioCodec != null || s.SampleRate != null || s.Channels != null || s.BitrateBps != null;

    private static string Dur(long ms) { var t = TimeSpan.FromMilliseconds(ms); return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}"; }

    private static IReadOnlyList<DetailSection> BuildSections(LibraryRow r, MediaSummary? s)
    {
        var sizeConv = new SizeConverter();
        string Size(long b) => (string)sizeConv.Convert(b, typeof(string), "", System.Globalization.CultureInfo.CurrentCulture);
        var general = new List<DetailLine>
        {
            new("Title", r.DisplayTitle), new("File name", r.FileName), new("Path", r.Path), new("Type", r.Kind),
            new("Format", r.Extension.Length > 0 ? r.Extension : "Unknown"), new("Size", Size(r.Size)),
        };
        if (r.ModifiedUtc != null) general.Add(new("Modified", r.ModifiedUtc.Value.ToLocalTime().ToString("dd MMM yyyy, HH:mm")));
        if (r.AddedUtc != null) general.Add(new("Added to library", r.AddedUtc.Value.ToLocalTime().ToString("dd MMM yyyy, HH:mm")));
        if (r.LastPlayedUtc != null) general.Add(new("Last played", r.LastPlayedUtc.Value.ToLocalTime().ToString("dd MMM yyyy, HH:mm")));
        if (r.Tags.Count > 0) general.Add(new("Tags", r.TagsText));
        if (r.Favorite) general.Add(new("Favorite", "Yes"));
        if (r.IsMissing) general.Add(new("Status", "Missing"));
        var sections = new List<DetailSection> { new("General", general) };
        if (s == null) return sections;

        var video = new List<DetailLine>(); var audio = new List<DetailLine>();
        if (r.IsVideo)
        {
            if (s.DurationMs is { } d) video.Add(new("Duration", Dur(d)));
            if (s.Width is { } w && s.Height is { } h) video.Add(new("Resolution", $"{w} x {h}"));
            if (s.FrameRate is { } fps) video.Add(new("Frame rate", $"{fps:0.###} fps"));
            if (s.VideoCodec != null) video.Add(new("Video codec", s.VideoCodec));
        }
        else if (s.DurationMs is { } d2) audio.Add(new("Duration", Dur(d2)));
        if (s.AudioCodec != null) audio.Add(new("Audio codec", s.AudioCodec));
        if (s.SampleRate is { } sr) audio.Add(new("Sample rate", $"{sr:N0} Hz"));
        if (s.Channels is { } ch) audio.Add(new("Channels", ch switch { 1 => "1 (mono)", 2 => "2 (stereo)", _ => ch.ToString() }));
        if (s.BitrateBps is { } br) audio.Add(new("Bitrate", $"{br / 1000.0:0.#} kbps"));
        if (!r.IsVideo)
        {
            if (s.Artist != null) audio.Add(new("Artist", s.Artist));
            if (s.Album != null) audio.Add(new("Album", s.Album));
        }
        if (video.Count > 0) sections.Add(new("Video", video));
        if (audio.Count > 0) sections.Add(new("Audio", audio));
        return sections;
    }

    private void SaveCacheSoon()
    {
        _saveCacheCts?.Cancel();
        var cts = _saveCacheCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, cts.Token);
                int rev = _summaries.Revision;
                if (rev == _savedCacheRevision) return;
                await _summaryStore.SaveAsync(_summaries.Snapshot());
                _savedCacheRevision = rev;
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Writes the metadata cache now (used when the window closes). Safe to call at any time.</summary>
    public void FlushCache()
    {
        try { if (_summaries.Revision != _savedCacheRevision) _summaryStore.SaveAsync(_summaries.Snapshot()).Wait(1500); } catch { }
    }

    public IReadOnlyList<LibraryRow> AllRows => _rows;
}
