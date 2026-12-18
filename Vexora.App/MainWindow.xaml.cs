using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class MainWindow : Window
{
    private readonly VlcPlayer _player = new();
    private readonly MainViewModel _vm;
    private const string Media = "Media|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm;*.mp3;*.flac;*.wav;*.m4a;*.ogg|All files|*.*";

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm = new MainViewModel(_player);
        Overlay.DataContext = _vm;
        Video.Loaded += (_, _) => Video.MediaPlayer = _player.Native;
        Overlay.KeyDown += Keys;
        Closed += (_, _) => { _vm.Shutdown(); Video.MediaPlayer = null; _player.Dispose(); Video.Dispose(); };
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
