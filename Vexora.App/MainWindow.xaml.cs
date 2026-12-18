using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class MainWindow : Window
{
    private readonly VlcPlayer _player = new();
    private readonly MainViewModel _vm;
    private readonly LibraryViewModel _lib;
    private readonly PlaylistManager _mgr;
    private readonly AvManager _av;
    private EqualizerWindow? _eqWin; private SyncWindow? _syncWin; private SubtitleSettingsWindow? _subWin;
    private Point _dragStart; private MediaItem? _dragItem;
    private const string Media = "Media|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm;*.mp3;*.flac;*.wav;*.m4a;*.ogg|All files|*.*";

    public MainWindow()
    {
        InitializeComponent();
        var store = new JsonLibraryStore();
        _vm = new MainViewModel(_player);
        _mgr = new PlaylistManager(_vm, store);
        _vm.Manager = _mgr;
        _av = new AvManager(_vm, _player, store);
        DataContext = _vm;
        Overlay.DataContext = _vm;
        _lib = new LibraryViewModel(store, new MediaScanner());
        LibPanel.DataContext = _lib;
        RecentPanel.DataContext = _lib;
        _vm.Opened += _lib.Record;
        Loaded += async (_, _) => { await _mgr.LoadAsync(); await _lib.LoadAsync(); await _av.LoadAsync(); };
        Video.Loaded += (_, _) => Video.MediaPlayer = _player.Native;
        Overlay.KeyDown += Keys;
        Closed += (_, _) => { _mgr.Flush(); _av.Flush(); _vm.Shutdown(); Video.MediaPlayer = null; _player.Dispose(); Video.Dispose(); };
    }

    private void ShowLibrary(object s, RoutedEventArgs e) { _vm.ShowPlaylist = true; Tabs.SelectedIndex = 1; }
    private void ShowRecent(object s, RoutedEventArgs e) { _vm.ShowPlaylist = true; Tabs.SelectedIndex = 2; }
    private async void AddLibraryFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) await _lib.AddFolderAsync(d.FolderName);
    }
    private void PlayPath(string path)
    {
        if (!File.Exists(path)) { _vm.Status = "File not found: " + Path.GetFileName(path); return; }
        int i = _vm.Playlist.ToList().FindIndex(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) _vm.Start(i); else _vm.Add(new[] { path });
    }
    private void LibPlay(object s, MouseButtonEventArgs e) { if (((ListBox)s).SelectedItem is LibraryItem i) PlayPath(i.Path); }
    private void RecentPlay(object s, MouseButtonEventArgs e)
    {
        if (((ListBox)s).SelectedItem is not RecentEntry r) return;
        if (File.Exists(r.Path)) PlayPath(r.Path);
        else if (MessageBox.Show(this, "This file was moved or deleted.\nRemove it from recent history?", "File not found", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _lib.RemoveRecent(r);
    }
    private void RemoveRecent(object s, RoutedEventArgs e) { if (((FrameworkElement)s).DataContext is RecentEntry r) _lib.RemoveRecent(r); }
    private void RemoveFolder(object s, RoutedEventArgs e) { if (((FrameworkElement)s).DataContext is string f) _ = _lib.RemoveFolderAsync(f); }
    private void ClearRecent(object s, RoutedEventArgs e) => _lib.ClearRecent();
    private void RecentOpened(object s, RoutedEventArgs e)
    {
        RecentMenu.Items.Clear();
        foreach (var r in _lib.Recent.Take(15))
        {
            var path = r.Path;
            var mi = new MenuItem { Header = r.Name.Replace("_", "__") };
            mi.Click += (_, _) => PlayPath(path);
            RecentMenu.Items.Add(mi);
        }
        if (RecentMenu.Items.Count == 0) { RecentMenu.Items.Add(new MenuItem { Header = "(empty)", IsEnabled = false }); return; }
        RecentMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear Recent History" };
        clear.Click += ClearRecent;
        RecentMenu.Items.Add(clear);
    }
    private string? Prompt(string title, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 12), MinWidth = 260 };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 70, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 70 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(box); panel.Children.Add(row);
        var w = new Window { Title = title, Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }
    private void NewPlaylist(object s, RoutedEventArgs e) { if (Prompt("New playlist", "My playlist") is { } n) _mgr.NewPlaylist(n); }
    private void RenamePlaylist(object s, RoutedEventArgs e) { if (_mgr.Current != null && Prompt("Rename playlist", _mgr.Current.Data.Name) is { } n) _mgr.Rename(n); }
    private void DeletePlaylist(object s, RoutedEventArgs e)
    {
        if (_mgr.Current != null && MessageBox.Show(this, $"Delete playlist \"{_mgr.Current.Data.Name}\"?\nYour media files are not deleted.", "Delete playlist", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _mgr.DeleteCurrent();
    }
    private void AddFiles(object s, RoutedEventArgs e) => _mgr.AddPaths(Pick(Media, true));
    private async void AddFolderToPlaylist(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) != true) return;
        _vm.Status = "Scanning folder...";
        var found = await new MediaScanner().ScanAsync(new[] { d.FolderName }, null, CancellationToken.None);
        _mgr.AddPaths(found.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase).Select(i => i.Path));
    }
    private void ImportM3u(object s, RoutedEventArgs e) { foreach (var f in Pick("Playlists|*.m3u;*.m3u8")) _vm.Status = _mgr.Import(f); }
    private void ExportM3u(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "M3U8 playlist|*.m3u8", FileName = _mgr.Current?.Data.Name ?? "playlist" };
        if (d.ShowDialog(this) == true) _vm.Status = _mgr.Export(d.FileName);
    }
    private void ClearPlaylist(object s, RoutedEventArgs e)
    {
        if (_vm.Playlist.Count > 0 && MessageBox.Show(this, "Remove all tracks from this playlist?\nYour media files are not deleted.", "Clear playlist", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _mgr.Clear();
    }
    private void MoveTracks(object s, RoutedEventArgs e) => _mgr.Move(PlaylistList.SelectedItems.Cast<MediaItem>().ToList(), int.Parse((string)((FrameworkElement)s).Tag));
    private void RemoveTracks(object s, RoutedEventArgs e) => _mgr.Remove(PlaylistList.SelectedItems.Cast<MediaItem>());
    private void QueueMove(object s, RoutedEventArgs e) { if (QueueList.SelectedItem is MediaItem m) _mgr.MoveQueue(m, int.Parse((string)((FrameworkElement)s).Tag)); }
    private void QueueRemove(object s, RoutedEventArgs e) { if (QueueList.SelectedItem is MediaItem m) _mgr.Queue.Remove(m); }
    private void QueueClear(object s, RoutedEventArgs e) => _mgr.Queue.Clear();
    private void Ctx(object s, RoutedEventArgs e)
    {
        var parts = ((string)((FrameworkElement)s).Tag).Split('|');
        string? path = parts[0] switch { "lib" => (LibList.SelectedItem as LibraryItem)?.Path, "recent" => (RecentList.SelectedItem as RecentEntry)?.Path, _ => (PlaylistList.SelectedItem as MediaItem)?.Path };
        if (path == null) return;
        switch (parts[1])
        {
            case "play": PlayPath(path); break;
            case "add": _mgr.AddPaths(new[] { path }); break;
            case "next": _mgr.QueueNext(path); break;
            case "queue": _mgr.Enqueue(path); break;
        }
    }
    private static ListBoxItem? ItemAt(ListBox lb, object src) => src is DependencyObject d ? ItemsControl.ContainerFromElement(lb, d) as ListBoxItem : null;
    private void SelectOnRightClick(object s, MouseButtonEventArgs e)
    {
        var lb = (ListBox)s;
        if (ItemAt(lb, e.OriginalSource) is { IsSelected: false } it) { lb.UnselectAll(); it.IsSelected = true; }
    }
    private void DragStart(object s, MouseButtonEventArgs e) { _dragStart = e.GetPosition(null); _dragItem = ItemAt(PlaylistList, e.OriginalSource)?.Content as MediaItem; }
    private void DragMove(object s, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;
        var d = e.GetPosition(null) - _dragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _dragItem; _dragItem = null;
        DragDrop.DoDragDrop(PlaylistList, new DataObject("vexora-track", item), DragDropEffects.Move);
    }
    private void PlaylistDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData("vexora-track") is MediaItem m) _mgr.MoveTo(m, ItemAt(PlaylistList, e.OriginalSource)?.Content as MediaItem);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] f) _mgr.AddPaths(f.Where(File.Exists).Concat(f.Where(Directory.Exists).SelectMany(Scan)));
    }
    private string[] Pick(string filter, bool many = false)
    {
        var d = new OpenFileDialog { Filter = filter, Multiselect = many };
        return d.ShowDialog(this) == true ? d.FileNames : Array.Empty<string>();
    }
    private void OpenFile(object s, RoutedEventArgs e) => _vm.Add(Pick(Media));
    private void OpenFiles(object s, RoutedEventArgs e) => _vm.Add(Pick(Media, true));
    private void OpenFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) _vm.Add(Scan(d.FolderName));
    }
    private static IEnumerable<string> Scan(string dir)
    {
        var types = Media.Split('|')[1].Replace("*", "").Split(';');
        return Directory.EnumerateFiles(dir).Where(f => types.Contains(Path.GetExtension(f).ToLowerInvariant())).Order();
    }
    private void Dropped(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        _vm.Add(paths.Where(File.Exists).Concat(paths.Where(Directory.Exists).SelectMany(Scan)));
    }
    private void Subtitle(object s, RoutedEventArgs e)
    {
        foreach (var f in Pick("Subtitles|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.smi;*.sup|All files|*.*")) _av.AddSubtitleFile(f);
    }
    private void Snapshot(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "PNG|*.png", FileName = "vexora-snapshot.png" };
        if (d.ShowDialog(this) == true) _vm.Snapshot(d.FileName);
    }
    private void Fullscreen(object s, RoutedEventArgs e) => ToggleFullscreen();
    private WindowState _prevState;
    private void ToggleFullscreen()
    {
        bool enter = WindowStyle != WindowStyle.None;
        if (enter) _prevState = WindowState;
        WindowState = WindowState.Normal;
        WindowStyle = enter ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = enter ? ResizeMode.NoResize : ResizeMode.CanResize;
        Bar.Visibility = enter ? Visibility.Collapsed : Visibility.Visible;
        WindowState = enter ? WindowState.Maximized : _prevState;
    }
    private void VideoClick(object s, MouseButtonEventArgs e) { if (e.ClickCount == 2) ToggleFullscreen(); }
    private void PlaySelected(object s, MouseButtonEventArgs e)
    {
        if (PlaylistList.SelectedItem is MediaItem item) _vm.Start(_vm.Playlist.IndexOf(item));
    }
    private void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox) return;
        if (e.Key == Key.Space) _vm.PlayPauseCommand.Execute(null);
        else if (e.Key == Key.F) ToggleFullscreen();
        else if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) ToggleFullscreen();
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) _vm.Add(Pick(Media));
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.S) _vm.ToggleSubtitlesCommand.Execute(null);
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.V) _av.CycleSubtitle();
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.B) _av.CycleAudio();
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.J) _av.AdjustAudioDelay(-50);
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.K) _av.AdjustAudioDelay(50);
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.G) _av.AdjustSubtitleDelay(-50);
        else if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.H) _av.AdjustSubtitleDelay(50);
        else if (Keyboard.Modifiers == ModifierKeys.Control && (e.Key == Key.D0 || e.Key == Key.NumPad0)) _av.ResetSync();
        else return;
        e.Handled = true;
    }

    // ---- Phase 2D: audio and subtitle menus, tools and shortcuts ----
    private static MenuItem Entry(string header, bool isChecked, RoutedEventHandler? click, bool enabled = true)
    {
        var mi = new MenuItem { Header = header.Replace("_", "__"), IsChecked = isChecked, IsEnabled = enabled };
        if (click != null) mi.Click += click;
        return mi;
    }
    private void AudioTracksOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, AudioTrackMenu)) return;
        _av.RefreshTracks();
        var m = AudioTrackMenu; m.Items.Clear();
        if (!_av.AudioTracks.Any(t => t.Id >= 0)) { m.Items.Add(Entry("(no audio tracks in this media)", false, null, false)); return; }
        m.Items.Add(Entry(_av.AudioSummary, false, null, false));
        m.Items.Add(new Separator());
        m.Items.Add(Entry("Default track (first)", false, (_, _) => _av.SelectDefaultAudio()));
        foreach (var t in _av.AudioTracks) { var id = t.Id; m.Items.Add(Entry(t.Label, t.IsActive, (_, _) => _av.SelectAudio(id))); }
    }
    private void SubTracksOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SubTrackMenu)) return;
        _av.RefreshTracks();
        var m = SubTrackMenu; m.Items.Clear();
        if (!_av.SubtitleTracks.Any(t => t.Id >= 0)) { m.Items.Add(Entry("(no subtitle tracks - use Add Subtitle File)", false, null, false)); return; }
        m.Items.Add(Entry(_av.SubtitleSummary, false, null, false));
        m.Items.Add(new Separator());
        foreach (var t in _av.SubtitleTracks) { var id = t.Id; m.Items.Add(Entry(t.Label, t.IsActive, (_, _) => _av.SelectSubtitle(id))); }
    }
    private void DevicesOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, AudioDeviceMenu)) return;
        _av.RefreshDevices();
        var m = AudioDeviceMenu; m.Items.Clear();
        var named = _av.Devices.Where(d => d.Id.Length > 0).ToList();
        if (named.Count == 0) { m.Items.Add(Entry("(device list unavailable)", false, null, false)); return; }
        m.Items.Add(Entry("Automatic (system default)", _av.PreferredDevice == null, (_, _) => _av.SelectDevice(null)));
        m.Items.Add(new Separator());
        foreach (var d in named) { var id = d.Id; m.Items.Add(Entry(d.Name, d.IsActive && _av.PreferredDevice != null, (_, _) => _av.SelectDevice(id))); }
    }
    private void NextAudio(object s, RoutedEventArgs e) => _av.CycleAudio();
    private void NextSubtitle(object s, RoutedEventArgs e) => _av.CycleSubtitle();
    private void AudioDelayUp(object s, RoutedEventArgs e) => _av.AdjustAudioDelay(50);
    private void AudioDelayDown(object s, RoutedEventArgs e) => _av.AdjustAudioDelay(-50);
    private void SubDelayUp(object s, RoutedEventArgs e) => _av.AdjustSubtitleDelay(50);
    private void SubDelayDown(object s, RoutedEventArgs e) => _av.AdjustSubtitleDelay(-50);
    private void ResetSync(object s, RoutedEventArgs e) => _av.ResetSync();
    private void ShowEqualizer(object s, RoutedEventArgs e)
    {
        if (_eqWin != null) { _eqWin.Activate(); return; }
        _eqWin = new EqualizerWindow(_av) { Owner = this };
        _eqWin.Closed += (_, _) => _eqWin = null;
        _eqWin.Show();
    }
    private void ShowSync(object s, RoutedEventArgs e)
    {
        if (_syncWin != null) { _syncWin.Activate(); return; }
        _syncWin = new SyncWindow(_av) { Owner = this };
        _syncWin.Closed += (_, _) => _syncWin = null;
        _syncWin.Show();
    }
    private void ShowSubSettings(object s, RoutedEventArgs e)
    {
        if (_subWin != null) { _subWin.Activate(); return; }
        _subWin = new SubtitleSettingsWindow(_av) { Owner = this };
        _subWin.Closed += (_, _) => _subWin = null;
        _subWin.Show();
    }
    private void Quit(object s, RoutedEventArgs e) => Close();
    private void About(object s, RoutedEventArgs e) => MessageBox.Show(this, "VEXORA 0.1\nPowered by LibVLC", "About VEXORA");
}
