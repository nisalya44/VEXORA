using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>One row in the Bookmarks tab. Wraps the stored record; the record itself is only changed through SessionState.</summary>
public sealed class BookmarkItem : ObservableObject
{
    public Bookmark Model { get; }
    public bool PastEnd { get; private set; }
    public BookmarkItem(Bookmark model) => Model = model;

    public string Id => Model.Id;
    public long TimeMs => Model.TimeMs;
    public string TimeText => TimeFormat.Format(Model.TimeMs);
    public string Name => Model.Name;
    public string Note => Model.Note;
    public bool HasNote => Model.Note.Length > 0;
    public string Title => TimeText + " — " + Name;
    public string Detail => PastEnd ? "Past the end of this file (it may have been replaced)" : "";
    public bool HasDetail => PastEnd;

    public void Refresh(long durationMs)
    {
        PastEnd = durationMs > 0 && Model.TimeMs > durationMs;
        OnPropertyChanged(string.Empty);                    // every property
    }
}

/// <summary>
/// Bookmarks of the media that is currently selected. They live in Session.Bookmarks inside the one settings file and are matched by
/// normalised path (case-insensitive), so other files' bookmarks are never shown, changed or lost. Saving uses the existing debounced writer.
/// </summary>
public sealed partial class BookmarkManager : ObservableObject
{
    private readonly MainViewModel _vm;
    private readonly SettingsService _settings;
    private string _path = "";

    public ObservableCollection<BookmarkItem> Items { get; } = new();

    [ObservableProperty] private IReadOnlyList<TimelineMarker> markers = Array.Empty<TimelineMarker>();
    [ObservableProperty] private string newName = "";
    [ObservableProperty] private string newNote = "";
    [ObservableProperty] private BookmarkItem? selectedItem;

    public BookmarkManager(MainViewModel vm, SettingsService settings)
    {
        _vm = vm; _settings = settings;
        vm.PropertyChanged += OnVmChanged;
        Reload();
    }

    private SessionState S => _settings.Current.Session;
    public bool HasMedia => _path.Length > 0;
    public bool HasItems => Items.Count > 0;
    public string CountText => !HasMedia ? "No media open" : Items.Count == 1 ? "1 bookmark" : Items.Count + " bookmarks";
    public string EmptyText => !HasMedia
        ? _vm.Selected is { IsNetwork: true } ? "Bookmarks are not available for network streams." : "Open a video to add bookmarks."
        : "No bookmarks for this media yet.\nUse Add bookmark below, or the bookmark button on the control bar.";

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Selected)) Reload();
        else if (e.PropertyName == nameof(MainViewModel.DurationMs)) Changed();      // length became known: hide markers that lie past the end
    }

    private void Reload()
    {
        _path = _vm.Selected is { IsNetwork: false } m ? BookmarkRules.NormalizePath(m.Path) : "";
        Items.Clear();
        if (_path.Length > 0) foreach (var b in S.BookmarksFor(_path)) Items.Add(new BookmarkItem(b));
        Changed();
    }

    private void Changed()
    {
        long len = _vm.DurationMs;
        foreach (var i in Items) i.Refresh(len);
        Markers = Items.Where(i => !i.PastEnd).Select(i => new TimelineMarker(i.TimeMs, i.Name)).ToList();
        OnPropertyChanged(nameof(HasMedia)); OnPropertyChanged(nameof(HasItems)); OnPropertyChanged(nameof(CountText)); OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>Adds a bookmark at the current playback position (playing or paused).</summary>
    public bool Add(string? name, string? note)
    {
        if (!HasMedia || !_vm.HasLoadedMedia) { _vm.Status = "Play a video first to add a bookmark"; return false; }
        long t = Math.Clamp(_vm.CurrentTimeMs, 0, _vm.DurationMs);
        var b = S.AddBookmark(_path, t, name, note, out var error);
        if (b == null) { _vm.Status = error; return false; }
        _settings.Save();
        Reload();
        SelectedItem = Items.FirstOrDefault(i => i.Id == b.Id);
        _vm.Status = "Bookmark added: " + (SelectedItem?.Title ?? b.Name);
        return true;
    }

    /// <summary>Add button of the Bookmarks tab: uses the name and note typed there, then clears them.</summary>
    public void AddFromPanel()
    {
        if (Add(NewName, NewNote)) { NewName = ""; NewNote = ""; }
    }

    public void Update(BookmarkItem item, string? name, string? note)
    {
        if (!S.UpdateBookmark(item.Id, name, note)) return;
        _settings.Save();
        Changed();
        _vm.Status = "Bookmark updated";
    }

    public void Remove(BookmarkItem item)
    {
        if (!S.RemoveBookmark(item.Id)) return;
        Items.Remove(item);
        _settings.Save();
        Changed();
        _vm.Status = "Bookmark deleted";
    }

    /// <summary>Deletes every bookmark of the current media (and only that media).</summary>
    public int Clear()
    {
        if (!HasMedia) return 0;
        int n = S.ClearBookmarks(_path);
        if (n > 0) { _settings.Save(); Reload(); _vm.Status = n == 1 ? "1 bookmark deleted" : n + " bookmarks deleted"; }
        return n;
    }

    public void Jump(BookmarkItem item)
    {
        if (_vm.SeekToMs(item.TimeMs)) _vm.Status = "Bookmark: " + item.Title;
    }

    public void Previous()
    {
        long now = _vm.CurrentTimeMs;
        var t = Items.LastOrDefault(i => !i.PastEnd && i.TimeMs < now - 1500);
        if (t == null) { _vm.Status = Items.Count == 0 ? "No bookmarks" : "No earlier bookmark"; return; }
        SelectedItem = t; Jump(t);
    }

    public void Next()
    {
        long now = _vm.CurrentTimeMs;
        var t = Items.FirstOrDefault(i => !i.PastEnd && i.TimeMs > now + 500);
        if (t == null) { _vm.Status = Items.Count == 0 ? "No bookmarks" : "No later bookmark"; return; }
        SelectedItem = t; Jump(t);
    }

    public void JumpToMarker(TimelineMarker m)
    {
        var item = Items.FirstOrDefault(i => i.TimeMs == m.TimeMs && i.Name == m.Label) ?? Items.FirstOrDefault(i => i.TimeMs == m.TimeMs);
        if (item == null) return;
        SelectedItem = item; Jump(item);
    }
}
