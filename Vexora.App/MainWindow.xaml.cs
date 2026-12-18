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
    private const string Media = "Media|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm;*.mp3;*.flac;*.wav;*.m4a;*.ogg|All files|*.*";

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm = new MainViewModel(_player);
        Overlay.DataContext = _vm;
        _lib = new LibraryViewModel(new JsonLibraryStore(), new MediaScanner());
        LibPanel.DataContext = _lib;
        RecentPanel.DataContext = _lib;
        _vm.Opened += _lib.Record;
        Loaded += async (_, _) => await _lib.LoadAsync();
        Video.Loaded += (_, _) => Video.MediaPlayer = _player.Native;
        Overlay.KeyDown += Keys;
        Closed += (_, _) => { _vm.Shutdown(); Video.MediaPlayer = null; _player.Dispose(); Video.Dispose(); };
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
        foreach (var f in Pick("Subtitles|*.srt;*.ass;*.ssa;*.vtt;*.sub")) _vm.AddSubtitle(f);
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
        if (_vm.Selected is { } item) _vm.Start(_vm.Playlist.IndexOf(item));
    }
    private void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox) return;
        if (e.Key == Key.Space) _vm.PlayPauseCommand.Execute(null);
        else if (e.Key == Key.F) ToggleFullscreen();
        else if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) ToggleFullscreen();
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) _vm.Add(Pick(Media));
        else return;
        e.Handled = true;
    }
    private void Quit(object s, RoutedEventArgs e) => Close();
    private void About(object s, RoutedEventArgs e) => MessageBox.Show(this, "VEXORA 0.1\nPowered by LibVLC", "About VEXORA");
}
