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
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _index = -1;
    private int _volume = 80;
    private double _speed = 1;
    private bool _apply;
    private long _seekTick;
    private double? _pendingSeek;       // resume position waiting for the media to become seekable
    private int _seekTries;
    private long _lastPointTick;
    private int _appliedDefaultVolume;
    private double _appliedDefaultSpeed;

    public ObservableCollection<MediaItem> Playlist { get; } = new();
    public event Action<string>? Opened;
    public Func<bool, string?>? NextPicker;
    /// <summary>Asked when resume mode is "ask": file name and saved time in milliseconds. Returns true to resume.</summary>
    public Func<string, long, bool>? ConfirmResume;
    public object? Manager { get; set; }
    private long _startTick;

    private PlaybackSettings Pb => _settings.Current.Playback;

    private void GoNext(bool auto)
    {
        if (auto && Environment.TickCount64 - _startTick < 1500) return; // ignore stale or duplicate end events
        string? path = NextPicker != null ? NextPicker(auto) : (_index + 1 < Playlist.Count ? Playlist[_index + 1].Path : null);
        if (path != null) PlayPath(path, resume: false);
    }

    /// <summary>Plays a file, adding it to the playlist first if needed. <paramref name="resume"/> allows the saved-position rules to apply (opening, not skipping).</summary>
    public void PlayPath(string path, bool resume = true)
    {
        int i = Playlist.ToList().FindIndex(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0) { Playlist.Add(new MediaItem(path)); i = Playlist.Count - 1; }
        Start(i, resume);
    }

    [ObservableProperty] private MediaItem? selected;
    [ObservableProperty] private string status = "Ready";
    [ObservableProperty] private bool showPlaylist;

    public MainViewModel(IPlayer player, SettingsService settings)
    {
        _player = player;
        _settings = settings;
        ApplyDefaults(initial: true);
        settings.Changed += OnSettingsChanged;
        var ui = Dispatcher.CurrentDispatcher;
        // VLC raises events on its own thread; hop to the UI thread.
        player.Ended += () => ui.BeginInvoke(() => GoNext(true));
        player.Failed += () => ui.BeginInvoke(() => Status = "Can't play this file");
        _timer.Tick += (_, _) =>
        {
            if (_apply && _player.IsPlaying) { _player.Volume = _volume; _player.Rate = (float)_speed; _apply = false; }
            if (_pendingSeek is double ps && _player.IsPlaying && _player.Length > 0)
            {
                _player.Position = (float)ps;
                // Done once playback is at (or past) the target; otherwise try again for a moment while LibVLC finishes opening the file.
                if (_player.Position >= ps - 0.02 || ++_seekTries > 12) _pendingSeek = null;
            }
            if (Environment.TickCount64 - _seekTick > 400) OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(Clock));
            if (Pb.ResumeMode != PlaybackSettings.ResumeNever && _player.IsPlaying && Environment.TickCount64 - _lastPointTick > 15_000)
            {
                _lastPointTick = Environment.TickCount64;
                SavePosition();
            }
        };
        _timer.Start();
    }

    // ---- defaults from Preferences ----
    private void ApplyDefaults(bool initial)
    {
        var pb = Pb;
        // At startup the defaults become the current values. Later they only change when the default itself was edited,
        // so a volume or speed the user picked with the player controls is never overridden by unrelated preference changes.
        if (initial || pb.DefaultVolume != _appliedDefaultVolume) Volume = pb.DefaultVolume;
        if (initial || pb.DefaultSpeed != _appliedDefaultSpeed) Speed = pb.DefaultSpeed;
        _appliedDefaultVolume = pb.DefaultVolume;
        _appliedDefaultSpeed = pb.DefaultSpeed;
        if (initial) _apply = true;
    }

    private void OnSettingsChanged(string section)
    {
        if (section is "Playback" or SettingsService.All) ApplyDefaults(initial: false);
        if (section is "General" or SettingsService.All)
        {
            var s = _settings.Current;
            if (!s.General.RememberLastMedia) s.Session.LastMediaPath = null;
            else if (Selected != null) s.Session.LastMediaPath = Selected.Path;
        }
    }

    public double Position { get => _player.Position; set { _seekTick = Environment.TickCount64; _player.Position = (float)value; } }

    /// <summary>Remembers the position of the file that is open (for resume and session restore). Safe to call at any time.</summary>
    public void SavePosition()
    {
        var s = _settings.Current;
        if (Selected == null) return;
        if (s.General.RememberLastMedia) s.Session.LastMediaPath = Selected.Path;
        long length = _player.Length;
        if (length > 0 && s.Playback.ResumeMode != PlaybackSettings.ResumeNever)
            s.Session.SetResume(Selected.Path, _player.Position, _player.Time);
        _settings.Save();
    }

    public void Shutdown() { _timer.Stop(); _settings.Changed -= OnSettingsChanged; }

    public string Clock => $"{Format(_player.Time)} / {Format(_player.Length)}";
    public int Volume { get => _volume; set { SetProperty(ref _volume, value); _player.Volume = value; } }
    public double Speed { get => _speed; set { SetProperty(ref _speed, value); _player.Rate = (float)value; } }
    private static string Format(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss");
    public static string FormatTime(long ms) => Format(ms);

    public void Add(IEnumerable<string> paths)
    {
        int first = Playlist.Count; string? existing = null;
        foreach (var p in paths.Where(File.Exists))
        {
            if (Playlist.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) { existing ??= p; continue; }
            Playlist.Add(new MediaItem(p));
        }
        int added = Playlist.Count - first;
        if (added > 0)
        {
            int mode = _settings.Current.Playlist.OpenPanelBehavior;       // 0 leave as is, 1 when several files, 2 always
            if (mode == 2 || (mode == 1 && added > 1)) ShowPlaylist = true;
        }
        int target = added > 0 ? first : existing != null ? Playlist.ToList().FindIndex(m => string.Equals(m.Path, existing, StringComparison.OrdinalIgnoreCase)) : -1;
        if (target < 0) return;
        if (Pb.AutoPlayOnOpen) Start(target, resume: true);
        else Select(target, "Ready: ");     // "start playing automatically" is off: load it and wait for Play
    }

    /// <summary>Selects a file without playing it. Used when opening with auto-play off and when a previous session is restored.</summary>
    private void Select(int i, string statusPrefix)
    {
        _index = i;
        Selected = Playlist[i];
        Status = statusPrefix + Selected.Name;
    }

    /// <summary>
    /// Restores the file from the previous session: it is selected and ready, and Play continues it.
    /// It is only selected if it is already in the current playlist, so restoring a session never edits a saved playlist.
    /// </summary>
    public bool Prepare(string path)
    {
        int i = Playlist.ToList().FindIndex(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || !File.Exists(path)) return false;
        Select(i, "Restored last session: ");
        return true;
    }

    public void Start(int i, bool resume = false)
    {
        if (i < 0 || i >= Playlist.Count) return;
        SavePosition();                       // where the previous file was left
        _index = i;
        _startTick = Environment.TickCount64;
        _lastPointTick = Environment.TickCount64;
        Selected = Playlist[i];
        _pendingSeek = null; _seekTries = 0;
        if (!File.Exists(Selected.Path)) { Status = "File not found"; return; }
        Status = Selected.Name;
        if (resume) _pendingSeek = ResolveResume(Selected);
        if (_settings.Current.General.RememberLastMedia) { _settings.Current.Session.LastMediaPath = Selected.Path; _settings.Save(); }
        Opened?.Invoke(Selected.Path);
        _player.Play(Selected.Path);
        _apply = true;
    }

    private double? ResolveResume(MediaItem item)
    {
        var mode = Pb.ResumeMode;
        if (mode == PlaybackSettings.ResumeNever) return null;
        var point = _settings.Current.Session.FindResume(item.Path);
        if (point == null) return null;
        if (mode == PlaybackSettings.ResumeAsk && ConfirmResume != null && !ConfirmResume(item.Name, point.TimeMs)) return null;
        Status = "Resuming " + item.Name + " at " + Format(point.TimeMs);
        return point.Position;
    }

    public void AddSubtitle(string path) => Status = _player.AddSubtitle(path) ? "Subtitle added" : "Play a video first";
    public void Snapshot(string path) => Status = _player.Snapshot(path) ? "Snapshot saved" : "Snapshot failed";

    [RelayCommand] private void PlayPause()
    {
        if (_player.IsPlaying || (_player.Time > 0 && _player.Position < 0.999f)) _player.TogglePause();
        else Start(Math.Max(_index, 0), resume: true);
    }
    [RelayCommand] private void ToggleSubtitles() => Status = _player.ToggleSubtitles();
    [RelayCommand] private void Stop()
    {
        // Stop means "I'm done with this file": forget where it was, so it starts from the beginning next time.
        if (Selected != null) { _settings.Current.Session.ClearResume(Selected.Path); _settings.Save(); }
        _pendingSeek = null;
        _player.Stop();
    }
    [RelayCommand] private void Next() => GoNext(false);
    [RelayCommand] private void Previous() => Start((Selected == null ? 0 : Playlist.IndexOf(Selected)) - 1);
    [RelayCommand] private void Mute() => _player.Mute = !_player.Mute;
    [RelayCommand] private void VolumeStep(string d) { Volume = Math.Clamp(Volume + int.Parse(d), 0, 100); Status = "Volume " + Volume + "%"; }
    [RelayCommand] private void SetSpeed(string s) => Speed = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    [RelayCommand] private void TogglePlaylist() => ShowPlaylist = !ShowPlaylist;
    [RelayCommand] private void SeekForward() => SeekBy(Pb.SeekForwardSeconds);
    [RelayCommand] private void SeekBackward() => SeekBy(-Pb.SeekBackwardSeconds);

    private void SeekBy(int seconds)
    {
        long length = _player.Length;
        if (length <= 0) { Status = "Nothing to seek in"; return; }
        long target = Math.Clamp(_player.Time + seconds * 1000L, 0, Math.Max(0, length - 500));
        Position = target / (double)length;
        Status = (seconds > 0 ? "Forward " : "Back ") + Math.Abs(seconds) + " s";
    }

    /// <summary>Forgets every saved resume position (Preferences > Playback).</summary>
    public void ClearResumePoints()
    {
        _settings.Current.Session.ResumePoints.Clear();
        _settings.Save();
        Status = "Saved resume positions cleared";
    }
}
