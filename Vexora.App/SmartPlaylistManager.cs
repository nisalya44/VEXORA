using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public sealed class SmartEntry : ObservableObject
{
    public SmartPlaylist Data { get; private set; }
    public List<LibraryRow>? Matches { get; private set; }          // null until the library has loaded
    public SmartEntry(SmartPlaylist data) => Data = data;
    public string Label => Matches == null ? Data.Name : $"{Data.Name} ({Matches.Count})";
    public void Set(SmartPlaylist data) { Data = data; OnPropertyChanged(nameof(Label)); }
    public void Set(List<LibraryRow> matches) { Matches = matches; OnPropertyChanged(nameof(Label)); }
}

/// <summary>
/// The saved Smart Playlists and their current members. Members are recalculated from the library rows whenever the library publishes new ones;
/// only the list on screen is handed to <see cref="PlaylistManager"/>, which never writes it into a manual playlist.
/// </summary>
public partial class SmartPlaylistManager : ObservableObject
{
    private readonly SmartPlaylistStore _store;
    private readonly string _dataDirectory;
    private readonly PlaylistManager _playlists;
    private readonly MainViewModel _vm;
    private IReadOnlyList<LibraryRow>? _rows;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(10) };   // "in the last N days" moves with time

    public ObservableCollection<SmartEntry> Items { get; } = new();
    [ObservableProperty] private SmartEntry? selected;

    public IReadOnlyList<LibraryRow> Rows => _rows ?? Array.Empty<LibraryRow>();

    public SmartPlaylistManager(string dataDirectory, PlaylistManager playlists, MainViewModel vm)
    {
        _dataDirectory = dataDirectory; _store = new SmartPlaylistStore(dataDirectory); _playlists = playlists; _vm = vm;
        playlists.SmartLeft += () => Selected = null;
        _clock.Tick += (_, _) => Recalculate();
        _clock.Start();
    }

    public async Task LoadAsync()
    {
        foreach (var p in await _store.LoadAsync()) Items.Add(new SmartEntry(p));
        Recalculate();
    }

    /// <summary>True when a rule or the sort order depends on the play history.</summary>
    public bool UsesHistory => Items.Any(e => e.Data.Sort == LibrarySort.LastPlayed || e.Data.Conditions.Any(c => c.Field == SmartField.LastPlayed));

    public void Update(IReadOnlyList<LibraryRow> rows) { _rows = rows; TitlesChanged(); }

    /// <summary>Re-reads watched state and corrections, then works the playlists out again.</summary>
    public void TitlesChanged()
    {
        var records = new TitleRecordStore(System.IO.Path.Combine(_dataDirectory, "titles.json")).Load();
        foreach (var row in Rows) row.Titles = records.GetValueOrDefault(row.Path);
        Recalculate();
    }

    private int _generation;

    /// <summary>Works out every playlist on a worker thread; a newer request replaces an older one.</summary>
    private async void Recalculate()
    {
        int generation = ++_generation;
        if (_rows is not { } rows || Items.Count == 0) return;
        var work = Items.Select(e => (Entry: e, e.Data)).ToList();
        var now = DateTime.UtcNow;
        var results = await Task.Run(() => work.Select(w => SmartRules.Evaluate(w.Data, rows, now)).ToList());
        if (generation != _generation) return;
        for (int i = 0; i < work.Count; i++)
            if (ReferenceEquals(work[i].Entry.Data, work[i].Data)) work[i].Entry.Set(results[i]);     // not edited meanwhile
        if (Selected is { Matches: { } m } s && _playlists.ActiveSmartId == s.Data.Id) _playlists.RefreshSmart(Paths(m));
    }

    private static List<string> Paths(IEnumerable<LibraryRow> rows) => rows.Select(r => r.Path).ToList();

    partial void OnSelectedChanged(SmartEntry? value) { if (value != null) Show(value); }

    /// <summary>Puts the matches, freshly sorted, in the playlist view. Playback is not touched.</summary>
    private void Show(SmartEntry e)
    {
        if (_rows != null) e.Set(SmartRules.Evaluate(e.Data, _rows, DateTime.UtcNow));
        _playlists.ShowSmart(e.Data.Id, e.Data.Name, Paths(e.Matches ?? new()));
    }

    public void PlayAll()
    {
        if (Selected == null) { _vm.Status = "Choose a Smart Playlist first"; return; }
        Show(Selected);
        _playlists.PlayAllCommand.Execute(null);
    }

    public void AddToQueue()
    {
        if (Selected?.Matches is not { } m) { _vm.Status = "Choose a Smart Playlist first"; return; }
        int n = 0;
        foreach (var r in m.Where(r => !r.IsMissing && File.Exists(r.Path))) { _playlists.Queue.Add(new MediaItem(r.Path)); n++; }
        _vm.Status = n == 0 ? "Nothing playable to add" : $"Added {n} track(s) to the queue";
    }

    public bool CanAdd => Items.Count < SmartRules.MaxPlaylists;

    /// <summary>Adds a new definition or replaces the one with the same id, shows it and saves.</summary>
    public async Task SaveAsync(SmartPlaylist data)
    {
        data.Sanitize();
        var e = Items.FirstOrDefault(i => i.Data.Id == data.Id);
        if (e == null) { if (!CanAdd) return; Items.Add(e = new SmartEntry(data)); }
        else e.Set(data);
        if (_rows != null) e.Set(SmartRules.Evaluate(data, _rows, DateTime.UtcNow));
        if (ReferenceEquals(Selected, e)) Show(e); else Selected = e;
        await PersistAsync();
    }

    public async Task DeleteAsync(SmartEntry e)
    {
        bool active = _playlists.ActiveSmartId == e.Data.Id;
        Items.Remove(e);
        if (active) _playlists.LeaveSmart();
        await PersistAsync();
    }

    private async Task PersistAsync()
    {
        if (!await _store.SaveAsync(Items.Select(i => i.Data))) _vm.Status = "Could not save the Smart Playlists";
    }
}
