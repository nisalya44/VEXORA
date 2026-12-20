using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>One screenshot card in the gallery. Holds a copy of the catalogue record; the thumbnail is loaded only while the card is on screen.</summary>
public sealed partial class ScreenshotItemViewModel : ObservableObject
{
    private readonly ThumbnailCache _cache;
    private CancellationTokenSource? _cts;

    public ScreenshotItemViewModel(ScreenshotRecord record, ThumbnailCache cache) { Record = record; _cache = cache; }

    public ScreenshotRecord Record { get; private set; }
    public string Id => Record.Id;
    public string Title => Record.DisplayName;
    public string SourceText => string.IsNullOrWhiteSpace(Record.SourceTitle) ? "No source video" : Record.SourceTitle!;
    public string TimeText => ScreenshotFormat.Timestamp(Record.TimestampMs);
    public string DateText => ScreenshotFormat.Date(Record);
    public string ResolutionText => ScreenshotFormat.Resolution(Record.Width, Record.Height);
    public bool IsFavorite => Record.Favorite;
    public bool IsImported => Record.Imported;

    [ObservableProperty] private BitmapSource? thumbnail;
    /// <summary>True once the picture file is known to be gone (checked in the background) or could not be decoded.</summary>
    [ObservableProperty] private bool isMissing;
    [ObservableProperty] private bool thumbnailFailed;

    /// <summary>Takes the newest catalogue data without replacing the card, so selection and scroll position survive.</summary>
    public void Update(ScreenshotRecord record) { Record = record; OnPropertyChanged(string.Empty); }

    /// <summary>Called when the card appears. Decodes a small thumbnail on a background thread.</summary>
    public async void LoadThumbnail()
    {
        if (Thumbnail != null) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await _cache.GetAsync(Record.ImagePath, Record.Width, cts.Token);
            if (cts.IsCancellationRequested) return;
            Thumbnail = img;
            ThumbnailFailed = img == null;
            if (img == null && !File.Exists(Record.ImagePath)) IsMissing = true;
        }
        catch (OperationCanceledException) { }
        catch { ThumbnailFailed = true; }
    }

    /// <summary>Called when the card scrolls away: stops pending work and lets go of the bitmap (the cache still has it).</summary>
    public void ReleaseThumbnail()
    {
        _cts?.Cancel(); _cts = null;
        Thumbnail = null;
    }
}

public sealed record DeleteReport(int Deleted, int Kept, List<string> Problems);
public sealed record ImportReport(int Imported, int Duplicates, int Invalid, int Failed);

/// <summary>
/// Data and rules behind the Screenshot Manager window. Works on its own copies of the catalogue records, runs every disk operation
/// off the UI thread, and never touches playback, bookmarks, resume data or settings.
/// </summary>
public sealed partial class ScreenshotManagerViewModel : ObservableObject, IDisposable
{
    private readonly IScreenshotCatalogue _store;
    private readonly Func<string?> _currentMedia;
    private readonly Dictionary<string, ScreenshotItemViewModel> _all = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private CancellationTokenSource _cts = new();
    private int _reloadQueued;
    private bool _disposed;

    public ScreenshotManagerViewModel(IScreenshotCatalogue store, ThumbnailCache cache, Func<string?> currentMedia)
    {
        _store = store; Cache = cache; _currentMedia = currentMedia;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyQuery(); };
        _store.Changed += OnStoreChanged;
    }

    public ThumbnailCache Cache { get; }
    public string CaptureFolder => _store.CaptureFolder;

    [ObservableProperty] private ObservableCollection<ScreenshotItemViewModel> items = new();
    [ObservableProperty] private bool isLoading = true;
    [ObservableProperty] private string countText = "";
    [ObservableProperty] private string emptyTitle = "";
    [ObservableProperty] private string emptyHint = "";
    [ObservableProperty] private bool isEmpty;
    [ObservableProperty] private string status = "";
    [ObservableProperty] private int sortIndex;

    private string _search = "";
    public string SearchText
    {
        get => _search;
        set { if (SetProperty(ref _search, value ?? "")) { _searchTimer.Stop(); _searchTimer.Start(); } }   // wait for a pause in typing, then filter once
    }

    private ScreenshotFilterKind _filter = ScreenshotFilterKind.All;
    public ScreenshotFilterKind Filter { get => _filter; set { if (SetProperty(ref _filter, value)) ApplyQuery(); } }
    partial void OnSortIndexChanged(int value) => ApplyQuery();

    // ------------------------------------------------------------------ selection and the details panel
    private readonly List<ScreenshotItemViewModel> _selection = new();
    public IReadOnlyList<ScreenshotItemViewModel> Selection => _selection;
    public int SelectionCount => _selection.Count;
    public bool HasSelection => _selection.Count > 0;
    public bool HasMany => _selection.Count > 1;
    public bool HasSingle => _selection.Count == 1;
    public ScreenshotItemViewModel? Single => _selection.Count == 1 ? _selection[0] : null;
    public string SelectionText => _selection.Count + " selected";

    [ObservableProperty] private string editTitle = "";
    [ObservableProperty] private string editTags = "";
    [ObservableProperty] private string editNotes = "";
    [ObservableProperty] private bool editFavorite;
    private bool _loadingEdit;
    private bool _dirty;
    partial void OnEditTitleChanged(string value) { if (!_loadingEdit) _dirty = true; }
    partial void OnEditTagsChanged(string value) { if (!_loadingEdit) _dirty = true; }
    partial void OnEditNotesChanged(string value) { if (!_loadingEdit) _dirty = true; }

    public string DetailSource => Single is { } s && !string.IsNullOrWhiteSpace(s.Record.SourcePath) ? s.Record.SourcePath! : "Not linked to a video";
    public string DetailTime => ScreenshotFormat.Timestamp(Single?.Record.TimestampMs);
    public string DetailDuration => ScreenshotFormat.Timestamp(Single?.Record.DurationMs);
    public string DetailCaptured => Single is { } s ? ScreenshotFormat.DateTimeText(s.Record) : "";
    public string DetailResolution => Single is { } s ? ScreenshotFormat.Resolution(s.Record.Width, s.Record.Height) : "";
    public string DetailSize => Single is { } s ? ScreenshotFormat.FileSize(s.Record.FileSize) : "";
    public string DetailPath => Single?.Record.ImagePath ?? "";
    public bool DetailMissing => Single?.IsMissing == true;
    public bool CanOpenSource => Single is { } s && !string.IsNullOrWhiteSpace(s.Record.SourcePath);
    public bool CanOpenSourceAtTime => CanOpenSource && Single!.Record.TimestampMs != null;

    [ObservableProperty] private BitmapSource? preview;
    private int _previewVersion;

    /// <summary>Called by the window whenever the list selection changes. Unsaved details of the previous selection are saved first.</summary>
    private int _selVersion;
    public async void SetSelection(IEnumerable<ScreenshotItemViewModel> selected)
    {
        var list = selected.ToList();
        int version = ++_selVersion;
        await CommitEditsAsync();
        if (version != _selVersion || _disposed) return;                  // a newer selection arrived while saving
        selected = list;
        _selection.Clear(); _selection.AddRange(selected);
        RaiseSelectionChanged();
        LoadEdit();
        await LoadPreviewAsync();
    }

    private void RaiseSelectionChanged()
    {
        foreach (var n in new[] { nameof(SelectionCount), nameof(HasSelection), nameof(HasMany), nameof(HasSingle), nameof(Single), nameof(SelectionText),
            nameof(DetailSource), nameof(DetailTime), nameof(DetailDuration), nameof(DetailCaptured), nameof(DetailResolution), nameof(DetailSize), nameof(DetailPath),
            nameof(DetailMissing), nameof(CanOpenSource), nameof(CanOpenSourceAtTime) })
            OnPropertyChanged(n);
    }

    private void LoadEdit()
    {
        _loadingEdit = true;
        try
        {
            var r = Single?.Record;
            EditTitle = r?.Title ?? ""; EditNotes = r?.Notes ?? ""; EditTags = ScreenshotFormat.JoinTags(r?.Tags); EditFavorite = r?.Favorite ?? false;
        }
        finally { _loadingEdit = false; _dirty = false; }
    }

    private async Task LoadPreviewAsync()
    {
        int version = ++_previewVersion;
        var item = Single;
        if (item == null) { Preview = null; return; }
        string path = item.Record.ImagePath;
        var img = await Task.Run(() => ImageInfo.Load(path, 1400));
        if (version != _previewVersion || _disposed) return;               // the selection moved on while decoding
        Preview = img;
        if (img == null && !File.Exists(path)) { item.IsMissing = true; _missing.Add(item.Id); OnPropertyChanged(nameof(DetailMissing)); }
    }

    /// <summary>Saves the name, notes, tags and favourite of the selected screenshot. Only the catalogue changes: the picture file is never rewritten.</summary>
    public async Task<bool> CommitEditsAsync()
    {
        if (!_dirty || Single is not { } item) { _dirty = false; return true; }
        _dirty = false;
        string title = EditTitle, notes = EditNotes; var tags = ScreenshotFormat.ParseTags(EditTags);
        return await _store.UpdateAsync(item.Id, r => { r.Title = title; r.Notes = notes; r.Tags = tags; });
    }

    public async Task SetFavoriteAsync(ScreenshotItemViewModel item, bool favorite) =>
        await _store.UpdateAsync(item.Id, r => r.Favorite = favorite);

    public async Task SetFavoriteForSelectionAsync(bool favorite)
    {
        foreach (var i in _selection.ToList()) await _store.UpdateAsync(i.Id, r => r.Favorite = favorite);
    }

    // ------------------------------------------------------------------ loading, filtering, missing files
    public async Task LoadAsync()
    {
        IsLoading = true;
        try { await _store.LoadAsync(); } catch { /* an unreadable catalogue simply starts empty */ }
        await ReloadAsync();
        IsLoading = false;
    }

    private void OnStoreChanged()
    {
        if (_disposed || Interlocked.Exchange(ref _reloadQueued, 1) == 1) return;             // several quick changes become one refresh
        _ui.BeginInvoke(DispatcherPriority.Background, new Action(async () => { Interlocked.Exchange(ref _reloadQueued, 0); if (!_disposed) await ReloadAsync(); }));
    }

    /// <summary>Reads the newest catalogue, keeps existing cards (so selection and scrolling survive), checks which files still exist, then re-applies the filter.</summary>
    public async Task ReloadAsync()
    {
        var records = _store.Snapshot();
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in records)
        {
            keep.Add(r.Id);
            if (_all.TryGetValue(r.Id, out var vm)) vm.Update(r); else _all[r.Id] = new ScreenshotItemViewModel(r, Cache);
        }
        foreach (var gone in _all.Keys.Where(k => !keep.Contains(k)).ToList()) { _all[gone].ReleaseThumbnail(); _all.Remove(gone); _missing.Remove(gone); }
        OnPropertyChanged(nameof(CaptureFolder));
        ApplyQuery();
        await CheckMissingAsync(records);
        ApplyQuery();
    }

    /// <summary>One background pass of cheap existence checks. Results are cached, so search and filtering never hit the disk.</summary>
    public async Task CheckMissingAsync(IReadOnlyList<ScreenshotRecord>? records = null)
    {
        records ??= _store.Snapshot();
        var token = _cts.Token;
        List<string> gone;
        try { gone = await Task.Run(() => records.Where(r => !File.Exists(r.ImagePath)).Select(r => r.Id).ToList(), token); }
        catch (OperationCanceledException) { return; }
        if (_disposed) return;
        _missing.Clear(); foreach (var id in gone) _missing.Add(id);
        foreach (var kv in _all) kv.Value.IsMissing = _missing.Contains(kv.Key);
        OnPropertyChanged(nameof(DetailMissing));
    }

    /// <summary>Called when another video starts, so the "Current media" view follows what is playing.</summary>
    public void CurrentMediaChanged() { if (Filter == ScreenshotFilterKind.CurrentMedia) ApplyQuery(); }

    public void ApplyQuery()
    {
        _searchTimer.Stop();
        var query = new ScreenshotQuery(SearchText, Filter, (ScreenshotSort)Math.Clamp(SortIndex, 0, 3), _currentMedia());
        var result = ScreenshotQueryEngine.Apply(_all.Values.Select(v => v.Record), query, r => _missing.Contains(r.Id), DateTime.UtcNow);
        var next = result.Select(r => _all[r.Id]).ToList();
        if (!next.SequenceEqual(Items))                                                              // an edit that changes nothing visible keeps the gallery (and the selection) as it is
            Items = new ObservableCollection<ScreenshotItemViewModel>(next);                         // otherwise one swap, so the gallery regenerates once
        int total = _all.Count;
        IsEmpty = Items.Count == 0;
        CountText = total == 0 ? "No screenshots" : Items.Count == total ? $"{total} screenshot{(total == 1 ? "" : "s")}" : $"{Items.Count} of {total}";
        (EmptyTitle, EmptyHint) = DescribeEmpty(total);
    }

    private (string, string) DescribeEmpty(int total)
    {
        if (total == 0) return ("No screenshots yet", "Press Ctrl+Shift+S while a video plays, or import existing images.");
        if (!string.IsNullOrWhiteSpace(SearchText)) return ("Nothing matches your search", "Try different words or clear the search box.");
        return Filter switch
        {
            ScreenshotFilterKind.CurrentMedia => string.IsNullOrWhiteSpace(_currentMedia()) ? ("No video is playing", "Play a video to see its screenshots here.") : ("No screenshots of this video", "Press Ctrl+Shift+S to capture one."),
            ScreenshotFilterKind.Favorites => ("No favorites yet", "Open a screenshot and tick Favorite."),
            ScreenshotFilterKind.Recent => ("Nothing captured recently", $"Screenshots from the last {ScreenshotQueryEngine.RecentDays} days appear here."),
            ScreenshotFilterKind.Missing => ("No missing files", "Every listed picture is still on disk."),
            _ => ("Nothing to show", ""),
        };
    }

    public string? CurrentMediaPath => _currentMedia();

    // ------------------------------------------------------------------ actions on the catalogue and on picture files
    public async Task<int> RemoveFromCatalogueAsync(IEnumerable<ScreenshotItemViewModel> list) =>
        await _store.RemoveAsync(list.Select(i => i.Id).ToList());

    public async Task<int> ClearCatalogueAsync() => await _store.ClearAsync();

    /// <summary>
    /// Deletes picture files that belong to catalogue entries and then removes those entries. Source videos are never involved.
    /// A file that is locked or cannot be deleted keeps its entry and is reported. A file that is already gone just loses its entry.
    /// Imported originals outside the screenshot folder are only deleted when <paramref name="includeImportedOriginals"/> is true.
    /// </summary>
    public async Task<DeleteReport> DeleteFilesAsync(IEnumerable<ScreenshotItemViewModel> list, bool includeImportedOriginals)
    {
        var targets = list.Select(i => i.Record).ToList();
        string folder = _store.CaptureFolder;
        var removeIds = new List<string>(); var problems = new List<string>(); int deleted = 0, kept = 0;
        await Task.Run(() =>
        {
            foreach (var r in targets)
            {
                var verdict = ScreenshotDeletePolicy.Evaluate(r, folder);
                if (verdict == DeleteVerdict.Refused) { problems.Add(r.DisplayName + ": not a picture file VEXORA may delete"); kept++; continue; }
                if (verdict == DeleteVerdict.NeedsExtraConfirmation && !includeImportedOriginals) { kept++; continue; }
                try
                {
                    if (File.Exists(r.ImagePath)) { File.Delete(r.ImagePath); deleted++; }
                    removeIds.Add(r.Id);
                }
                catch (Exception ex) { problems.Add(r.DisplayName + ": " + ex.Message); kept++; }       // locked or no permission: the entry stays
            }
        });
        Cache.Clear();
        if (removeIds.Count > 0) await _store.RemoveAsync(removeIds);
        return new DeleteReport(deleted, kept, problems);
    }

    /// <summary>Copies the pictures into <paramref name="folder"/> with collision-free names. The managed originals are not changed.</summary>
    public async Task<(int Copied, int Missing, int Failed)> ExportAsync(IEnumerable<ScreenshotItemViewModel> list, string folder)
    {
        var paths = list.Select(i => i.Record.ImagePath).ToList();
        return await Task.Run(() =>
        {
            int ok = 0, missing = 0, failed = 0;
            Directory.CreateDirectory(folder);
            foreach (var p in paths)
            {
                if (!File.Exists(p)) { missing++; continue; }
                try
                {
                    var dest = ScreenshotNaming.UniquePath(folder, Path.GetFileName(p), File.Exists);
                    File.Copy(p, dest, overwrite: false);
                    ok++;
                }
                catch { failed++; }
            }
            return (ok, missing, failed);
        });
    }

    public async Task<bool> ExportOneAsync(ScreenshotItemViewModel item, string destinationFile)
    {
        var src = item.Record.ImagePath;
        try { await Task.Run(() => File.Copy(src, destinationFile, overwrite: true)); return true; }          // the user chose this file name in a Save dialog
        catch { return false; }
    }

    /// <summary>
    /// Adds existing images to the catalogue. Each file is validated and its real size read. With <paramref name="copyIntoFolder"/> a copy is made in the
    /// screenshot folder (and the original is left alone); otherwise the image stays where it is. Duplicates are skipped.
    /// A source video is attached only when the caller was given one by the user.
    /// </summary>
    public async Task<ImportReport> ImportAsync(IEnumerable<string> files, bool copyIntoFolder, string? sourcePath)
    {
        int imported = 0, dup = 0, invalid = 0, failed = 0;
        string folder = _store.CaptureFolder;
        foreach (var file in files)
        {
            if (!ScreenshotImporter.IsSupported(file) || !File.Exists(file)) { invalid++; continue; }
            var result = await Task.Run<(int Status, ScreenshotRecord? Record)>(() =>
            {
                try
                {
                    var dims = ImageInfo.ReadSize(file);
                    if (dims == null) return (1, null);                                                       // not a readable image
                    string target = file;
                    if (copyIntoFolder && !ScreenshotPaths.IsInsideFolder(file, folder))
                    {
                        Directory.CreateDirectory(folder);
                        target = ScreenshotNaming.UniquePath(folder, Path.GetFileName(file), File.Exists);
                        File.Copy(file, target, false);                                                       // never overwrites; the original stays untouched
                    }
                    long size = new FileInfo(target).Length;
                    return (0, ScreenshotImporter.BuildRecord(target, dims.Value.Width, dims.Value.Height, size, DateTime.UtcNow, sourcePath));
                }
                catch { return (2, null); }
            });
            if (result.Status == 1) { invalid++; continue; }
            if (result.Status == 2 || result.Record == null) { failed++; continue; }
            if (_store.ContainsImage(result.Record.ImagePath)) { dup++; continue; }
            if (await _store.AddAsync(result.Record)) imported++; else dup++;
        }
        return new ImportReport(imported, dup, invalid, failed);
    }

    public Task ChooseCaptureFolderAsync(string? folder) => _store.SetCaptureFolderAsync(folder);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;                                   // no leaked subscription keeps this window alive
        _searchTimer.Stop();
        _cts.Cancel(); _cts.Dispose();
        foreach (var v in _all.Values) v.ReleaseThumbnail();
        Preview = null;
    }
}
