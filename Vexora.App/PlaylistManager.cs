using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

public sealed class PlaylistEntry : ObservableObject
{
    public PlaylistData Data { get; }
    public PlaylistEntry(PlaylistData d) => Data = d;
    public string Label => $"{Data.Name} ({Data.Paths.Count})";
    public void Refresh() => OnPropertyChanged(nameof(Label));
}

internal sealed class TrackComparer(int mode) : System.Collections.IComparer
{
    public int Compare(object? x, object? y)
    {
        var a = (MediaItem)x!; var b = (MediaItem)y!; var c = StringComparer.OrdinalIgnoreCase;
        if (mode == 2) return c.Compare(b.Name, a.Name);
        if (mode == 3) { int r = c.Compare(Path.GetExtension(a.Name), Path.GetExtension(b.Name)); if (r != 0) return r; }
        return c.Compare(a.Name, b.Name);
    }
}

public partial class PlaylistManager : ObservableObject
{
    private readonly MainViewModel _vm;
    private readonly ILibraryStore _store;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _loading, _cycle;
    private List<string> _bag = new();   // sources still to play in this shuffle round

    public ObservableCollection<PlaylistEntry> Playlists { get; } = new();
    public ObservableCollection<MediaItem> Queue { get; } = new();
    [ObservableProperty] private PlaylistEntry? current;
    [ObservableProperty] private bool shuffle;
    [ObservableProperty] private int repeat;   // 0 off, 1 all, 2 one
    [ObservableProperty] private string search = "";
    [ObservableProperty] private int sort;     // 0 original, 1 A-Z, 2 Z-A, 3 type
    public string CountText => $"{_vm.Playlist.Count} tracks";

    // ---- Smart Playlist view. While it is on, the player's list is calculated, and nothing in it is written to a manual playlist. ----
    [ObservableProperty] private SmartPlaylistManager? smart;
    public string? ActiveSmartId { get; private set; }
    public string ActiveSmartName { get; private set; } = "";
    public bool IsSmartActive => ActiveSmartId != null;
    public string SmartBanner => $"Showing Smart Playlist \"{ActiveSmartName}\"";
    public string BackText => $"Back to \"{Current?.Data.Name}\"";
    public event Action? SmartLeft;

    private void SetSmart(string? id, string name)
    {
        ActiveSmartId = id; ActiveSmartName = name;
        OnPropertyChanged(nameof(IsSmartActive)); OnPropertyChanged(nameof(SmartBanner)); OnPropertyChanged(nameof(BackText));
    }

    public void ShowSmart(string id, string name, IReadOnlyList<string> paths)
    {
        SetSmart(id, name);
        SetList(paths);
        ClearBag();
    }

    public void RefreshSmart(IReadOnlyList<string> matches)
    {
        if (!IsSmartActive) return;
        var current = _vm.Playlist.Select(m => m.Path).ToList();
        var next = SmartRules.Refresh(current, matches, _vm.Selected?.Path);
        if (!next.SequenceEqual(current)) SetList(next);          // the shuffle round carries on
    }

    private void SetList(IReadOnlyList<string> paths)
    {
        _loading = true;
        _vm.Playlist.Clear();
        foreach (var p in paths) _vm.Playlist.Add(new MediaItem(p));
        _loading = false;
        _vm.Reindex();
        OnPropertyChanged(nameof(CountText));
    }

    /// <summary>Back to the selected manual playlist. What is playing keeps playing.</summary>
    public void LeaveSmart()
    {
        if (!IsSmartActive) return;
        SetSmart(null, "");
        if (Current != null) Fill(Current);
        _vm.Reindex();
        SmartLeft?.Invoke();
    }

    private bool BlockedBySmart()
    {
        if (!IsSmartActive) return false;
        _vm.Status = "A Smart Playlist is filled by its rules. Go back to a playlist to edit it.";
        return true;
    }

    public PlaylistManager(MainViewModel vm, ILibraryStore store, SettingsService settings)
    {
        _vm = vm; _store = store; _settings = settings; vm.NextPicker = Pick; vm.BeforeListEdit = LeaveSmart;
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _ = _store.SavePlaylistsAsync(Snapshot()); };
        vm.Playlist.CollectionChanged += (_, _) => { if (!_loading) SyncCurrent(); };
    }

    private PlaylistState Snapshot() => new() { SelectedId = Current?.Data.Id, Shuffle = Shuffle, Repeat = Repeat, Playlists = Playlists.Select(p => p.Data).ToList() };
    private bool AutoSave => _settings.Current.Playlist.AutoSave;

    // With "automatically save playlist changes" off, edits live only until VEXORA closes; playlists.json is left exactly as it was.
    private void Save() { if (!AutoSave) return; _saveTimer.Stop(); _saveTimer.Start(); }

    /// <summary>Saves every playlist right now, whatever the auto-save setting is.</summary>
    public void SaveNow() { _saveTimer.Stop(); var s = Snapshot(); Task.Run(() => _store.SavePlaylistsAsync(s)).Wait(); }

    public void Flush() { _saveTimer.Stop(); if (AutoSave) SaveNow(); }
    private void ClearBag() { _bag.Clear(); _cycle = false; }

    private void SyncCurrent()
    {
        if (IsSmartActive) { OnPropertyChanged(nameof(CountText)); return; }
        if (Current == null) return;
        Current.Data.Paths = _vm.Playlist.Select(m => m.Path).ToList();
        Current.Data.Titles = TitlesOf(_vm.Playlist.Select(m => new M3uEntry(m.Path, m.Title)));
        Current.Refresh(); OnPropertyChanged(nameof(CountText)); ClearBag(); Save();
    }

    private static Dictionary<string, string>? TitlesOf(IEnumerable<M3uEntry> entries)
    {
        var map = new Dictionary<string, string>();
        foreach (var e in entries) if (e.Title != null && MediaSource.IsNetwork(e.Source)) map[e.Source] = e.Title;
        return map.Count == 0 ? null : map;
    }

    private void Fill(PlaylistEntry e)
    {
        _loading = true;
        _vm.Playlist.Clear();
        foreach (var p in e.Data.Paths) _vm.Playlist.Add(new MediaItem(p, e.Data.Titles?.GetValueOrDefault(p)));
        _loading = false;
        ClearBag(); OnPropertyChanged(nameof(CountText));
    }

    public async Task LoadAsync()
    {
        var st = await _store.LoadPlaylistsAsync();
        _loading = true;
        foreach (var d in st.Playlists) Playlists.Add(new PlaylistEntry(d));
        if (Playlists.Count == 0) Playlists.Add(new PlaylistEntry(new PlaylistData { Name = "Default" }));
        var pl = _settings.Current.Playlist;
        Shuffle = pl.ShuffleStartup switch { 1 => false, 2 => true, _ => st.Shuffle };
        Repeat = pl.RepeatStartup switch { 1 => 0, 2 => 1, 3 => 2, _ => Math.Clamp(st.Repeat, 0, 2) };
        Current = (pl.RestoreLastPlaylist ? Playlists.FirstOrDefault(p => p.Data.Id == st.SelectedId) : null) ?? Playlists[0];
        _loading = false;
        Fill(Current);
        if (st.Playlists.Any(p => p.Paths.Any(ProtectedUrl.IsLocked))) _vm.Status = ProtectedUrl.Help;
    }

    partial void OnCurrentChanged(PlaylistEntry? value)
    {
        if (value == null || _loading) return;
        bool wasSmart = IsSmartActive;
        SetSmart(null, "");
        Fill(value); Save();
        if (wasSmart) SmartLeft?.Invoke();
    }
    partial void OnShuffleChanged(bool value) { ClearBag(); Save(); }
    partial void OnRepeatChanged(int value) => Save();
    partial void OnSearchChanged(string value) => ApplyView();
    partial void OnSortChanged(int value) => ApplyView();

    private void ApplyView()   // display only: the saved order is never touched
    {
        if (CollectionViewSource.GetDefaultView(_vm.Playlist) is not ListCollectionView v) return;
        v.CustomSort = Sort == 0 ? null : new TrackComparer(Sort);
        v.Filter = Search.Length == 0 ? null : o => ((MediaItem)o).Name.Contains(Search, StringComparison.OrdinalIgnoreCase);
    }

    public void NewPlaylist(string name) { var e = new PlaylistEntry(new PlaylistData { Name = name }); Playlists.Add(e); Current = e; }
    public void Rename(string name) { if (Current == null || BlockedBySmart()) return; Current.Data.Name = name; Current.Refresh(); Save(); }
    public void DeleteCurrent()
    {
        if (Current == null || BlockedBySmart()) return;
        var gone = Current;
        int at = Playlists.IndexOf(gone);
        Playlists.Remove(gone);
        PlaylistEntry? stand = null;                            // the empty "Default" made when the last playlist goes
        if (Playlists.Count == 0) Playlists.Add(stand = new PlaylistEntry(new PlaylistData { Name = "Default" }));
        Current = Playlists[0]; Save();
        _history.Push($"Restored playlist \"{gone.Data.Name}\"", () =>
        {
            Playlists.Insert(Math.Min(at, Playlists.Count), gone);
            Current = gone;
            if (stand is { Data.Paths.Count: 0 }) Playlists.Remove(stand);
            Save();
        });
    }

    public int AddPaths(IEnumerable<string> paths)
    {
        var wanted = paths.ToList();
        if (wanted.Count > 0) LeaveSmart();                     // a cancelled file dialog changes nothing
        var have = _vm.Playlist.Select(m => m.Path).ToHashSet(MediaSource.Comparer);
        int n = 0; _loading = true;
        foreach (var p in wanted) if ((MediaSource.IsNetwork(p) || File.Exists(p)) && have.Add(p)) { _vm.Playlist.Add(new MediaItem(p)); n++; }
        _loading = false; SyncCurrent();
        _vm.Status = n == 0 ? "Nothing new to add" : $"Added {n} track(s)";
        return n;
    }

    /// <summary>Adds a stream to the current playlist without touching playback. False for an invalid address or a duplicate.</summary>
    public bool AddStream(string address, string? title)
    {
        if (!MediaSource.TryParse(address, out var url, out var error)) { _vm.Status = error; return false; }
        LeaveSmart();
        if (_vm.Playlist.Any(m => MediaSource.Same(m.Path, url))) { _vm.Status = "Already in this playlist"; return false; }
        var item = new MediaItem(url, MediaSource.CleanTitle(title));
        _vm.Playlist.Add(item);                                 // the collection change saves the playlist
        _vm.Status = "Added " + item.Name;
        return true;
    }

    public void Remove(IEnumerable<MediaItem> items) // playlist entries only, never files
    {
        if (BlockedBySmart()) return;
        var removed = UndoHistory.Positions(_vm.Playlist, items);
        _loading = true; foreach (var x in removed) _vm.Playlist.Remove(x.Item); _loading = false; SyncCurrent();
        RememberRemoved(removed);
    }
    public void Clear()
    {
        if (BlockedBySmart()) return;
        var removed = UndoHistory.Positions(_vm.Playlist, _vm.Playlist);
        _loading = true; _vm.Playlist.Clear(); _loading = false; SyncCurrent();
        RememberRemoved(removed);
    }

    // ---- Ctrl+Z ----
    private readonly UndoHistory _history = new();

    private void RememberRemoved(List<(int Index, MediaItem Item)> removed)
    {
        if (removed.Count == 0 || Current is not { } from) return;
        _history.Push($"Restored {removed.Count} track(s)", () =>
        {
            LeaveSmart();
            Current = from;                                     // show the playlist the tracks came from
            _loading = true;
            UndoHistory.Restore(_vm.Playlist, removed, (a, b) => MediaSource.Same(a.Path, b.Path));
            _loading = false;
            SyncCurrent(); _vm.Reindex();
        });
    }

    public void RemoveQueued(MediaItem item) => RemoveFromQueue(new[] { item });
    public void ClearQueue() => RemoveFromQueue(Queue.ToList());

    private void RemoveFromQueue(IEnumerable<MediaItem> items)
    {
        var removed = UndoHistory.Positions(Queue, items);
        if (removed.Count == 0) return;
        foreach (var x in removed.AsEnumerable().Reverse()) Queue.RemoveAt(x.Index);
        _history.Push($"Restored {removed.Count} queued track(s)", () => UndoHistory.Restore(Queue, removed));
    }

    public void Undo() => _vm.Status = _history.Undo() ?? "Nothing to undo";

    private bool CanReorder() { if (BlockedBySmart()) return false; if (Sort == 0 && Search.Length == 0) return true; _vm.Status = "Clear search and sorting to reorder"; return false; }

    public void Move(IList<MediaItem> sel, int delta)
    {
        if (!CanReorder()) return;
        var set = sel.Select(m => _vm.Playlist.IndexOf(m)).Where(i => i >= 0).ToHashSet();
        foreach (var i in delta < 0 ? set.OrderBy(i => i).ToList() : set.OrderByDescending(i => i).ToList())
        {
            int t = i + delta;
            if (t < 0 || t >= _vm.Playlist.Count || set.Contains(t)) continue;
            _vm.Playlist.Move(i, t); set.Remove(i); set.Add(t);
        }
    }

    public void MoveTo(MediaItem item, MediaItem? target)
    {
        if (!CanReorder()) return;
        int from = _vm.Playlist.IndexOf(item), to = target == null ? _vm.Playlist.Count - 1 : _vm.Playlist.IndexOf(target);
        if (from >= 0 && to >= 0 && from != to) _vm.Playlist.Move(from, to);
    }

    public string Import(string file)
    {
        try
        {
            var all = M3u.ParseEntries(File.ReadAllText(file, Encoding.UTF8), Path.GetDirectoryName(file) ?? "").DistinctBy(x => x.Source, MediaSource.Comparer).ToList();
            var ok = all.Where(x => MediaSource.IsNetwork(x.Source) || File.Exists(x.Source)).ToList();
            var e = new PlaylistEntry(new PlaylistData { Name = Path.GetFileNameWithoutExtension(file), Paths = ok.Select(x => x.Source).ToList(), Titles = TitlesOf(ok) });
            Playlists.Add(e); Current = e;
            return $"Imported {ok.Count} track(s)" + (all.Count > ok.Count ? $", {all.Count - ok.Count} missing skipped" : "");
        }
        catch (Exception ex) { return "Import failed: " + ex.Message; }
    }

    public bool HasNetworkEntries => _vm.Playlist.Any(m => m.IsNetwork);

    public string Export(string file)
    {
        try { File.WriteAllText(file, M3u.Write(_vm.Playlist.Select(m => new M3uEntry(m.Path, m.Title))), new UTF8Encoding(false)); int locked = _vm.Playlist.Count(m => ProtectedUrl.IsLocked(m.Path));
            return "Exported " + (_vm.Playlist.Count - locked) + " track(s)" + (locked > 0 ? $", {locked} locked address(es) left out" : ""); }
        catch (Exception ex) { return "Export failed: " + ex.Message; }
    }

    public void Enqueue(string path) => Enqueue(new MediaItem(path));
    public void Enqueue(MediaItem item) { Queue.Add(item); _vm.Status = "Added to queue"; }
    public void QueueNext(string path) => QueueNext(new MediaItem(path));
    public void QueueNext(MediaItem item) { Queue.Insert(0, item); _vm.Status = "Plays next"; }
    public void MoveQueue(MediaItem m, int delta)
    {
        int i = Queue.IndexOf(m), t = i + delta;
        if (i >= 0 && t >= 0 && t < Queue.Count) Queue.Move(i, t);
    }

    [RelayCommand] private void ToggleShuffle() => Shuffle = !Shuffle;
    [RelayCommand] private void CycleRepeat() => Repeat = (Repeat + 1) % 3;

    private readonly HashSet<string> _failed = new(MediaSource.Comparer);   // files LibVLC could not play; skipped until something plays again
    public void MarkFailed(string path) => _failed.Add(path);
    public void ClearFailed() => _failed.Clear();

    private bool Usable(MediaItem m) => m.IsNetwork || (!_failed.Contains(m.Path) && File.Exists(m.Path));

    /// <summary>Starts the current playlist from its first playable track. The queue and the shuffle/repeat settings stay as they are.</summary>
    [RelayCommand] private void PlayAll()
    {
        _failed.Clear(); ClearBag();
        var list = _vm.Playlist;
        int first = PlaylistOrder.Next(list.Count, -1, false, i => Usable(list[i]));
        if (first < 0) { _vm.Status = "Nothing playable in this playlist"; return; }
        _vm.Start(first, resume: false);
    }

    /// <summary>Chooses the next track: queue first, then repeat-one, shuffle bag, or sequential order. Missing and failed files are skipped.</summary>
    public MediaItem? Pick(bool auto)
    {
        // "Autoplay next track" off: a finished track just ends. Repeat One still repeats, because the user asked for exactly that.
        if (auto && !_settings.Current.Playback.AutoplayNext && Repeat != 2) { _vm.Status = "Finished (autoplay is off in Preferences)"; return null; }
        while (Queue.Count > 0) { var q = Queue[0]; Queue.RemoveAt(0); if (Usable(q)) return q; }
        var list = _vm.Playlist;
        if (list.Count == 0) return null;
        int cur = _vm.Selected == null ? -1 : list.IndexOf(_vm.Selected);
        if (auto && Repeat == 2 && cur >= 0 && Usable(list[cur])) return list[cur];
        if (Shuffle)
        {
            var set = list.Where(Usable).Select(m => m.Path).ToHashSet(MediaSource.Comparer);
            _bag.RemoveAll(p => !set.Contains(p));
            if (_bag.Count == 0)
            {
                if (_cycle && auto && Repeat == 0) { _cycle = false; return null; }
                var now = _vm.Selected?.Path;
                _bag = set.Where(p => set.Count == 1 || !MediaSource.Same(p, now)).ToList();
                _cycle = true;
            }
            if (_bag.Count == 0) return null;
            int k = Random.Shared.Next(_bag.Count); var pick = _bag[k]; _bag.RemoveAt(k); return list.First(m => MediaSource.Same(m.Path, pick));
        }
        int next = PlaylistOrder.Next(list.Count, cur, Repeat != 0, i => Usable(list[i]));
        return next < 0 ? null : list[next];
    }
}
