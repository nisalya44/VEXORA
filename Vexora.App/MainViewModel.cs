using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

public partial class MainViewModel : ObservableObject
{
    private readonly IPlayer _player;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _index = -1;
    private int _volume = 80;
    private double _speed = 1;
    private bool _apply;
    private long _seekTick;

    public ObservableCollection<MediaItem> Playlist { get; } = new();
    public event Action<string>? Opened;
    public Func<bool, string?>? NextPicker;
    public object? Manager { get; set; }
    private long _startTick;

    private void GoNext(bool auto)
    {
        if (auto && Environment.TickCount64 - _startTick < 1500) return; // ignore stale or duplicate end events
        string? path = NextPicker != null ? NextPicker(auto) : (_index + 1 < Playlist.Count ? Playlist[_index + 1].Path : null);
        if (path != null) PlayPath(path);
    }

    public void PlayPath(string path)
    {
        int i = Playlist.ToList().FindIndex(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0) { Playlist.Add(new MediaItem(path)); i = Playlist.Count - 1; }
        Start(i);
    }
    [ObservableProperty] private MediaItem? selected;
    [ObservableProperty] private string status = "Ready";
    [ObservableProperty] private bool showPlaylist;

    public MainViewModel(IPlayer player)
    {
        _player = player;
        var ui = Dispatcher.CurrentDispatcher;
        // VLC raises events on its own thread; hop to the UI thread.
        player.Ended += () => ui.BeginInvoke(() => GoNext(true));
        player.Failed += () => ui.BeginInvoke(() => Status = "Can't play this file");
        _timer.Tick += (_, _) =>
        {
            if (_apply && _player.IsPlaying) { _player.Volume = _volume; _player.Rate = (float)_speed; _apply = false; }
            if (Environment.TickCount64 - _seekTick > 400) OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(Clock));
        };
        _timer.Start();
    }

    public double Position { get => _player.Position; set { _seekTick = Environment.TickCount64; _player.Position = (float)value; } }
    public void Shutdown() => _timer.Stop();
    public string Clock => $"{Format(_player.Time)} / {Format(_player.Length)}";
    public int Volume { get => _volume; set { SetProperty(ref _volume, value); _player.Volume = value; } }
    public double Speed { get => _speed; set { SetProperty(ref _speed, value); _player.Rate = (float)value; } }
    private static string Format(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss");

    public void Add(IEnumerable<string> paths)
    {
        int first = Playlist.Count; string? existing = null;
        foreach (var p in paths.Where(File.Exists))
        {
            if (Playlist.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) { existing ??= p; continue; }
            Playlist.Add(new MediaItem(p));
        }
        if (Playlist.Count > first) Start(first); else if (existing != null) PlayPath(existing);
    }

    public void Start(int i)
    {
        if (i < 0 || i >= Playlist.Count) return;
        _index = i;
        _startTick = Environment.TickCount64;
        Selected = Playlist[i];
        if (!File.Exists(Selected.Path)) { Status = "File not found"; return; }
        Status = Selected.Name;
        Opened?.Invoke(Selected.Path);
        _player.Play(Selected.Path);
        _apply = true;
    }

    public void AddSubtitle(string path) => Status = _player.AddSubtitle(path) ? "Subtitle added" : "Play a video first";
    public void Snapshot(string path) => Status = _player.Snapshot(path) ? "Snapshot saved" : "Snapshot failed";

    [RelayCommand] private void PlayPause()
    {
        if (_player.IsPlaying || (_player.Time > 0 && _player.Position < 0.999f)) _player.TogglePause();
        else Start(Math.Max(_index, 0));
    }
    [RelayCommand] private void ToggleSubtitles() => Status = _player.ToggleSubtitles();
    [RelayCommand] private void Stop() => _player.Stop();
    [RelayCommand] private void Next() => GoNext(false);
    [RelayCommand] private void Previous() => Start((Selected == null ? 0 : Playlist.IndexOf(Selected)) - 1);
    [RelayCommand] private void Mute() => _player.Mute = !_player.Mute;
    [RelayCommand] private void VolumeStep(string d) => Volume = Math.Clamp(Volume + int.Parse(d), 0, 100);
    [RelayCommand] private void SetSpeed(string s) => Speed = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    [RelayCommand] private void TogglePlaylist() => ShowPlaylist = !ShowPlaylist;
}
