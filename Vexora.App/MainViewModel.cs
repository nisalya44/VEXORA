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
    private long? _pendingSeekMs;       // a bookmark / jump target waiting for the media to start (set by SeekToMs on a file that is not playing yet)
    private readonly DispatcherTimer _uiTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(66) };   // timeline only: a cheap position read ~15x per second
    private double _tlPos;
    private long _lastLen;
    private int _seekTries;
    private long _lastPointTick;
    private int _appliedDefaultVolume;
    private double _appliedDefaultSpeed;

    // ---- Phase 3C: resume state ----
    // A resume waits here until the media that was just opened is really seekable. The generation number is bumped whenever the file
    // changes or the user seeks/stops, so a callback that belongs to an older file can never seek a newer one.
    private sealed class PendingResume
    {
        public int Gen; public ResumePoint Point = new(); public long CreatedTick, AppliedTick, Target; public int Attempts;
    }
    private sealed record StartPlan(ResumePoint? Resume, bool ClearRecord, FileFingerprint? File);
    private PendingResume? _pending;
    private int _resumeGen;
    private string? _playingPath;            // normalised path of the file loaded in the player. Not always Selected: a file can be selected while another still plays
    private FileFingerprint? _playingFile;   // size and modified time read once when the file was opened (never on a checkpoint)
    private bool _naturalProgress;           // playback ran on its own for a while since the last seek or start
    private bool _completedFlag;             // the current file was already marked as watched
    private long _lastUserSeekTick, _seekCheckpointDue;
    private string? _suppressedPath;         // the user removed this file's position while it plays: do not save it again until it is reopened
    private string? _lastCpPath; private long _lastCpTimeMs = -1;
    private long _lastTimeMs, _lastLenMs;    // last position read while playing, used when the engine reports the end

    // ---- Phase 4B: network streams. While a stream is loaded _playingPath stays null, so no resume, bookmark or fingerprint code sees its URL. ----
    private readonly StreamTracker _stream = new();
    private int _sourceGen;                  // bumped on every new source or stop, so a queued engine event of an older one is dropped
    private bool _lastCanSeek = true;
    public StreamState StreamState => _stream.State;
    private bool StreamLoaded => _stream.State != StreamState.None;
    /// <summary>URL of the stream that is loaded and alive, else null.</summary>
    public string? PlayingStreamUrl { get; private set; }
    public bool CanSeek => !StreamLoaded || (_stream.Active && StreamTracker.CanSeek(_player.Length, _player.IsSeekable));

    public ObservableCollection<MediaItem> Playlist { get; } = new();
    public event Action<string>? Opened;
    public Func<bool, MediaItem?>? NextPicker;
    /// <summary>Raised before a file or stream that is not in the list is added to it (leaves a Smart Playlist view first).</summary>
    public Action? BeforeListEdit;
    /// <summary>The list was rebuilt around what is loaded: find its place again.</summary>
    public void Reindex() => _index = Selected == null ? -1 : Playlist.IndexOf(Selected);
    /// <summary>Asked when a saved position needs a decision (Resume mode "Ask", or the file changed). Shows the resume dialog.</summary>
    public Func<ResumePromptInfo, ResumePromptResult>? ConfirmResume;
    /// <summary>Raised after a resume record was added, changed, completed or removed (never on a plain playback tick).</summary>
    public event Action? ResumeChanged;
    public object? Manager { get; set; }
    private long _startTick;

    private PlaybackSettings Pb => _settings.Current.Playback;

    private void GoNext(bool auto)
    {
        if (auto && Environment.TickCount64 - _startTick < 1500) return; // ignore stale or duplicate end events
        var next = NextPicker != null ? NextPicker(auto) : (_index + 1 < Playlist.Count ? Playlist[_index + 1] : null);
        if (next == null) return;
        if (next.IsNetwork) OpenStream(next.Path, next.Title); else PlayPath(next.Path, resume: false);
    }

    /// <summary>A local file could not be played: skip it, once, so one bad file does not stall the playlist.</summary>
    private void OnFileFailed()
    {
        var bad = Selected;
        Status = "Can't play this file";
        if (bad == null || !Pb.AutoplayNext || Manager is not PlaylistManager m) return;
        m.MarkFailed(bad.Path);
        _startTick = 0;                                   // the failure can arrive well inside the duplicate-event window
        GoNext(true);
        if (ReferenceEquals(Selected, bad)) Status = "Can't play this file";
    }

    private int IndexOfPath(string path) => Playlist.ToList().FindIndex(m => MediaSource.Same(m.Path, path));

    /// <summary>Plays a file, adding it to the playlist first if needed. <paramref name="resume"/> allows the saved-position rules to apply (opening, not skipping).</summary>
    public void PlayPath(string path, bool resume = true) => OpenPath(path, resume ? ResumeIntent.Policy : ResumeIntent.None);

    /// <summary>
    /// Plays a file, adding it to the playlist if needed. Any prompt is shown first, so cancelling changes nothing:
    /// the current media keeps playing and the playlist is not edited.
    /// </summary>
    public void OpenPath(string path, ResumeIntent intent)
    {
        if (ProtectedUrl.IsLocked(path)) { Status = ProtectedUrl.Help; return; }
        if (MediaSource.IsNetwork(path)) { OpenStream(path, null); return; }
        if (!File.Exists(path)) { Status = "File not found: " + Path.GetFileName(path); return; }
        var plan = Plan(path, intent);
        if (plan == null) { Status = "Canceled"; return; }
        int i = IndexOfPath(path);
        if (i < 0) { BeforeListEdit?.Invoke(); i = IndexOfPath(path); }
        if (i < 0) { Playlist.Add(new MediaItem(path)); i = Playlist.Count - 1; }
        Begin(i, plan);
    }

    /// <summary>Adds a network stream to the playlist if needed and plays it. Returns false (changing nothing) for an invalid address.</summary>
    public bool OpenStream(string address, string? title)
    {
        if (!MediaSource.TryParse(address, out var url, out var error)) { Status = error; return false; }
        title = MediaSource.CleanTitle(title);
        int i = IndexOfPath(url);
        if (i < 0) { BeforeListEdit?.Invoke(); i = IndexOfPath(url); }
        if (i < 0) { Playlist.Add(new MediaItem(url, title)); i = Playlist.Count - 1; }
        else if (title != null && Playlist[i].Title != title) Playlist[i] = Playlist[i] with { Title = title };
        Begin(i, new StartPlan(null, false, null));
        return true;
    }

    /// <summary>
    /// Opens a video and jumps to <paramref name="ms"/> (used by "Open source at screenshot time"). Never asks about resuming and writes no resume,
    /// bookmark or history record of its own. If that video is already playing it only seeks, so playback is not restarted.
    /// </summary>
    public bool OpenPathAt(string path, long ms)
    {
        if (!File.Exists(path)) { Status = "File not found: " + Path.GetFileName(path); return false; }
        if (IsPlayingPath(path) && HasLoadedMedia) return SeekToMs(ms);
        OpenPath(path, ResumeIntent.None);
        if (!IsPlayingPath(path)) return false;
        _pendingSeekMs = Math.Max(0, ms);                                   // applied as soon as LibVLC can seek
        return true;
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
        // The generation is read on the engine's thread, when the event is raised, and compared on the UI thread.
        void OnUi(Action a) { int gen = _sourceGen; ui.BeginInvoke(() => { if (gen == _sourceGen) a(); }); }
        player.Ended += () => OnUi(() => { if (LoopHandlesEnd()) return; if (StreamLoaded) OnStreamEnded(); else { OnEnded(); GoNext(true); } });
        player.ReadyChanged += () => ui.BeginInvoke(() => ProcessPendingResume());
        player.Failed += () => OnUi(() => { if (StreamLoaded) OnStreamFailed(); else OnFileFailed(); });
        player.MediaStarted += () => OnUi(() => ChangeStream(_stream.OnPlaying));
        player.PausedChanged += () => OnUi(() => ChangeStream(_stream.OnPaused));
        player.BufferingChanged += p => OnUi(() => ChangeStream(() => _stream.OnBuffering(p)));
        _timer.Tick += (_, _) =>
        {
            if (_stream.Active) TrackStream(Environment.TickCount64);
            if (_apply && _player.IsPlaying) { _player.Volume = _volume; _player.Rate = (float)_speed; _apply = false; }
            if (_pending != null) ProcessPendingResume();
            if (_pendingSeekMs is long pm && _player.IsPlaying && _player.Length > 0 && CanSeek)
            {
                double f = Math.Clamp(pm / (double)_player.Length, 0, MaxSeekFraction(_player.Length));
                _player.Position = (float)f;
                _tlPos = f; _seekTick = Environment.TickCount64; OnPropertyChanged(nameof(TimelinePosition));
                NoteSeek(cancelResume: false);
                if (_player.Position >= f - 0.02 || ++_seekTries > 12) _pendingSeekMs = null;
            }
            if (Environment.TickCount64 - _seekTick > 400) OnPropertyChanged(nameof(Position));
            OnPropertyChanged(nameof(Clock));
            TrackPlayback(Environment.TickCount64);
        };
        _timer.Start();
        // The 250 ms timer above carries the playback logic (resume, defaults, saving). This one only keeps the timeline smooth:
        // it reads the position and raises a change only when it actually moved, so a paused video costs almost nothing.
        _uiTimer.Tick += (_, _) =>
        {
            var interval = TimeSpan.FromMilliseconds(LowEnd.Active(_settings.Current.Playback.LowEndMode) ? 200 : 66);
            if (_uiTimer.Interval != interval) _uiTimer.Interval = interval;
            if (Environment.TickCount64 - _seekTick > 400)
            {
                double p = _player.Position;
                if (Math.Abs(p - _tlPos) > 0.00003) { _tlPos = p; OnPropertyChanged(nameof(TimelinePosition)); }
            }
            long len = DurationMs;
            if (len != _lastLen) { _lastLen = len; OnPropertyChanged(nameof(DurationMs)); }
            bool canSeek = CanSeek;
            if (canSeek != _lastCanSeek) { _lastCanSeek = canSeek; OnPropertyChanged(nameof(CanSeek)); }
            RunLoop();
        };
        _uiTimer.Start();
    }

    // ---- defaults from Preferences ----
    private void ApplyDefaults(bool initial)
    {
        var pb = Pb;
        // At startup the defaults become the current values. Later they only change when the default itself was edited,
        // so a volume or speed the user picked with the player controls is never overridden by unrelated preference changes.
        // At startup the last chosen volume wins; editing the default later still applies it.
        if (initial) Volume = pb.Engine.AlwaysDefaultVolume ? pb.DefaultVolume : _settings.Current.Session.Volume ?? pb.DefaultVolume;
        else if (pb.DefaultVolume != _appliedDefaultVolume) Volume = pb.DefaultVolume;
        if (initial || pb.DefaultSpeed != _appliedDefaultSpeed) Speed = pb.DefaultSpeed;
        _appliedDefaultVolume = pb.DefaultVolume;
        _appliedDefaultSpeed = pb.DefaultSpeed;
        if (initial) _apply = true;
    }

    private void OnSettingsChanged(string section)
    {
        if (section is "Playback" or SettingsService.All) ApplyDefaults(initial: false);
        if (section == SettingsService.All)
        {
            if (_volume > MaxVolume) Volume = MaxVolume;
            OnPropertyChanged(nameof(ExtraLoud)); OnPropertyChanged(nameof(MaxVolume));
        }
        if (section is "General" or SettingsService.All)
        {
            var s = _settings.Current;
            if (!s.General.RememberLastMedia) s.Session.LastMediaPath = null;
            else if (Selected is { IsNetwork: false }) s.Session.LastMediaPath = Selected.Path;   // a stream never replaces the last local file
        }
    }

    public double Position { get => _player.Position; set { if (!CanSeek) return; _seekTick = Environment.TickCount64; NoteSeek(); LoopUserSeek((long)(value * _player.Length)); _player.Position = (float)value; } }

    // ---- Phase 3B: timeline ----
    /// <summary>Playback position 0..1 for the timeline. Updated ~15x per second, and immediately after a seek.</summary>
    public double TimelinePosition => _tlPos;
    /// <summary>Length of the media in milliseconds (0 when nothing is loaded).</summary>
    public long DurationMs => StreamLoaded && !_stream.Active ? 0 : _player.Length;
    /// <summary>Current playback time in milliseconds.</summary>
    public long CurrentTimeMs => _player.Time;
    /// <summary>True when media is loaded and can be seeked (playing or paused, not stopped).</summary>
    public bool HasLoadedMedia { get { try { return _player.Length > 0 && (_player.IsPlaying || _player.Time > 0); } catch { return false; } } }

    /// <summary>Never seek into the last half second: LibVLC would immediately report the end of the file.</summary>
    private static double MaxSeekFraction(long length) => length <= 0 ? 0 : Math.Max(0, (length - 500) / (double)length);

    /// <summary>One native seek on the running media. Used when a drag on the timeline ends, never while it is in progress.</summary>
    public void SeekFraction(double fraction)
    {
        long len = _player.Length;
        if (len <= 0 || !HasLoadedMedia) { Status = "Nothing to seek in"; return; }
        if (!CanSeek) { Status = "This stream can't be seeked"; return; }
        double f = Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, MaxSeekFraction(len));
        Position = f;                                           // also stamps _seekTick so the old position isn't drawn back for a moment
        _tlPos = f; OnPropertyChanged(nameof(TimelinePosition));
    }

    /// <summary>
    /// Jumps to a time. On a running or paused file this is a plain seek (no restart). If the selected file is not playing yet,
    /// it is started and the jump is applied as soon as LibVLC can seek.
    /// </summary>
    public bool SeekToMs(long ms)
    {
        ms = Math.Max(0, ms);
        if (HasLoadedMedia) { SeekFraction(ms / (double)Math.Max(1, _player.Length)); return CanSeek; }
        if (Selected == null) { Status = "Open a video first"; return false; }
        int i = Playlist.IndexOf(Selected);
        if (i < 0) { Status = "Open a video first"; return false; }
        Start(i, resume: false);
        _pendingSeekMs = ms;
        return true;
    }

    /// <summary>Remembers the position of the file that is open (for resume and session restore). Safe to call at any time.</summary>
    public void SavePosition() => SavePosition(CheckpointReason.Closing);

    public void SavePosition(CheckpointReason reason)
    {
        var s = _settings.Current;
        if (Selected == null && _playingPath == null) return;
        if (Selected is { IsNetwork: false } && s.General.RememberLastMedia) s.Session.LastMediaPath = Selected.Path;
        Checkpoint(reason);
        _settings.Save();
    }

    // ---------------------------------------------------------------- Phase 3C: checkpoints
    private SessionState S => _settings.Current.Session;
    private static bool SamePath(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    /// <summary>Normalised path of the file loaded in the player (null when nothing is). Read-only, for Media Information.</summary>
    public string? PlayingPath => _playingPath;
    private bool IsPlayingPath(string path) => SamePath(_playingPath, ResumeRules.NormalizePath(path));

    /// <summary>A file was played through to the end.</summary>
    public event Action<string>? Completed;

    /// <summary>
    /// Stores where the file that is loaded in the player is. Positions come from the engine's real time, the record is keyed by the
    /// file actually playing (not by the selection), and nothing is written when the position has barely moved. The write itself goes
    /// through the settings service, which debounces and orders them.
    /// </summary>
    private void Checkpoint(CheckpointReason reason, bool ended = false, long? time = null, long? length = null)
    {
        if (_playingPath is not { } path || SamePath(_suppressedPath, path)) return;
        if (_completedFlag && !ended) return;
        long len = length ?? _player.Length, t = time ?? _player.Time;
        if (len <= 0) return;                                           // unknown duration or nothing loaded: never invent a position
        if (!ended && SamePath(_lastCpPath, path) && Math.Abs(t - _lastCpTimeMs) < ResumeRules.MinChangeMs) return;
        var outcome = S.Checkpoint(path, t, len, _playingFile, Pb.CompletionPercent, _naturalProgress, ended, DateTime.Now);
        if (outcome is CheckpointOutcome.Saved or CheckpointOutcome.Unchanged) { _lastCpPath = path; _lastCpTimeMs = t; }
        if (outcome == CheckpointOutcome.Completed) _completedFlag = true;
        // Movie/TV watched state: only for real playback to the end, never for a seek alone.
        if (_naturalProgress && outcome != CheckpointOutcome.Ignored
            && ResumeRules.Classify(t, len, Pb.CompletionPercent, true, ended) == CheckpointKind.Complete) Completed?.Invoke(path);
        if (outcome is CheckpointOutcome.Saved or CheckpointOutcome.Completed) { _settings.Save(); ResumeChanged?.Invoke(); }
    }

    /// <summary>Called by the 250 ms timer: a few field reads, and a checkpoint only every 15 s, once after a seek, or when the end is reached.</summary>
    private void TrackPlayback(long now)
    {
        if (_playingPath != null && _player.IsPlaying)
        {
            _lastTimeMs = _player.Time; _lastLenMs = _player.Length;
            if (_lastTimeMs > 1000) (Manager as PlaylistManager)?.ClearFailed();   // something really played again
            if (_pending == null && now - _lastUserSeekTick > ResumeRules.NaturalProgressMs) _naturalProgress = true;
            if (!_ab.Active && !_completedFlag && _naturalProgress && _lastLenMs >= ResumeRules.MinMediaMs
                && _lastTimeMs >= ResumeRules.CompletionMs(_lastLenMs, Pb.CompletionPercent)) Checkpoint(CheckpointReason.Periodic);
            else if (now - _lastPointTick > ResumeRules.PeriodicCheckpointMs) { _lastPointTick = now; Checkpoint(CheckpointReason.Periodic); }
        }
        if (_seekCheckpointDue != 0 && now >= _seekCheckpointDue) { _seekCheckpointDue = 0; Checkpoint(CheckpointReason.Seek); }
    }

    /// <summary>A seek happened. A user seek also cancels a resume that has not been applied yet (the user wins).</summary>
    private void NoteSeek(bool cancelResume = true)
    {
        if (cancelResume) CancelResume();
        _lastUserSeekTick = Environment.TickCount64;
        _naturalProgress = false; _completedFlag = false;                  // a seek is not proof of having watched the end
        _seekCheckpointDue = _lastUserSeekTick + 1200;                     // one checkpoint after the seek has settled, however many seeks happened
    }

    private void OnEnded()
    {
        if (Environment.TickCount64 - _startTick < 1500) return;          // stale or duplicate end event of an older file
        if (_playingPath == null || _completedFlag) return;
        if (_lastLenMs > 0 && _lastTimeMs >= _lastLenMs * 0.9) Checkpoint(CheckpointReason.Ended, ended: true, time: _lastLenMs, length: _lastLenMs);
    }

    private void CancelResume() { _pending = null; _resumeGen++; }

    // ---------------------------------------------------------------- Phase 3C: applying a resume
    /// <summary>
    /// Applies the pending resume once, as soon as the right file is seekable: one exact-timestamp seek, then a short verification.
    /// Called by LibVLC readiness events (after hopping to the UI thread) and as a fallback by the 250 ms timer.
    /// </summary>
    private void ProcessPendingResume()
    {
        if (_pending is not { } p) return;
        if (p.Gen != _resumeGen) { _pending = null; return; }
        long now = Environment.TickCount64;
        if (p.AppliedTick == 0)
        {
            long len = _player.Length;
            if (!_player.IsSeekable || len <= 0)
            {
                if (now - p.CreatedTick > ResumeRules.ReadyTimeoutMs) { _pending = null; Status = "Couldn't resume: this media can't be seeked"; }
                return;
            }
            if (!ResumeRules.TryResolveTarget(p.Point, len, Pb.CompletionPercent, out long target, out var skip))
            {
                _pending = null;
                SkipResume(p, skip);
                return;
            }
            p.Target = target; p.Attempts = 1; p.AppliedTick = now;
            _player.SeekToTime(target);
            _tlPos = target / (double)len; _seekTick = now; OnPropertyChanged(nameof(TimelinePosition));
            NoteSeek(cancelResume: false);
            _seekCheckpointDue = 0;                                        // the position we just restored is already what is saved
            return;
        }
        if (now - p.AppliedTick < 600) return;                             // give the engine a moment before checking
        long t = _player.Time;
        if (t >= p.Target - 4000) { _pending = null; return; }            // landed (or already playing past it)
        if (p.Attempts >= 3) { _pending = null; Status = "Couldn't jump to the saved position"; return; }
        p.Attempts++; p.AppliedTick = now;
        _player.SeekToTime(p.Target);
    }

    private void SkipResume(PendingResume p, ResumeSkip skip)
    {
        switch (skip)
        {
            case ResumeSkip.DurationChanged:
                S.ClearResume(p.Point.Path);
                Status = "The file has changed since it was saved, so it started from the beginning";
                break;
            case ResumeSkip.NearEnd:
                S.MarkFinished(p.Point.Path, _player.Length, DateTime.Now);
                _completedFlag = true;
                break;
            default:
                S.ClearResume(p.Point.Path);
                break;
        }
        _settings.Save();
        ResumeChanged?.Invoke();
    }

    // ---------------------------------------------------------------- Phase 3C: deciding whether to resume
    private static ResumePoint Snapshot(ResumePoint r) => new()
    {
        Path = r.Path, Position = r.Position, TimeMs = r.TimeMs, SavedAt = r.SavedAt, DurationMs = r.DurationMs,
        LastPlayedAt = r.LastPlayedAt, FileSize = r.FileSize, FileModifiedUtcTicks = r.FileModifiedUtcTicks, Completed = r.Completed
    };

    /// <summary>
    /// Works out what starting this file should do, and asks the user if needed. Returns null when the user cancels.
    /// Nothing about playback or the saved position is changed here.
    /// </summary>
    private StartPlan? Plan(string path, ResumeIntent intent)
    {
        var file = FileFingerprint.TryRead(path);
        var plain = new StartPlan(null, false, file);
        if (intent == ResumeIntent.None) return plain;
        var rec = S.FindResume(path);
        if (intent == ResumeIntent.StartOver) return new StartPlan(null, rec != null, file);
        if (intent == ResumeIntent.Policy && Pb.ResumeMode == PlaybackSettings.ResumeNever) return plain;
        if (rec == null || rec.Completed) return plain;
        long saved = ResumeRules.SavedDuration(rec);
        long at = rec.TimeMs > 0 ? rec.TimeMs : (long)(rec.Position * saved);
        if (at < ResumeRules.MinResumeMs) return plain;

        // Ask mode always asks. A file that no longer matches the saved metadata is never resumed silently, whatever the mode.
        bool changed = ResumeRules.CompareFile(rec, file) == FileCheck.Changed;
        bool ask = (intent == ResumeIntent.Policy && Pb.ResumeMode == PlaybackSettings.ResumeAsk) || changed;
        if (ask && ConfirmResume != null)
        {
            double fraction = rec.Position > 0 ? rec.Position : saved > 0 ? at / (double)saved : 0;
            var info = new ResumePromptInfo(Path.GetFileNameWithoutExtension(path), path, at, saved, fraction, rec.LastPlayedAt, changed);
            switch (ConfirmResume(info))
            {
                case ResumePromptResult.Cancel: return null;
                case ResumePromptResult.StartOver: return new StartPlan(null, true, file);
            }
        }
        return new StartPlan(Snapshot(rec), false, file);
    }

    // ---------------------------------------------------------------- Phase 3C: Continue Watching actions
    /// <summary>"Remove Resume Position": forgets one file's position. Bookmarks, history and the playlist are untouched.</summary>
    public bool RemoveResume(string path)
    {
        bool removed = S.ClearResume(path);
        if (IsPlayingPath(path)) _suppressedPath = _playingPath;           // do not write it straight back from the running playback
        if (removed) { _settings.Save(); ResumeChanged?.Invoke(); }
        return removed;
    }

    /// <summary>"Mark as Finished": leaves Continue Watching and will not resume. Bookmarks are kept.</summary>
    public bool MarkResumeFinished(string path)
    {
        bool playing = IsPlayingPath(path);
        bool ok = S.MarkFinished(path, playing ? _player.Length : 0, DateTime.Now);
        if (playing) _completedFlag = true;
        if (ok) { _settings.Save(); ResumeChanged?.Invoke(); }
        return ok;
    }

    public int ResumeRecordCount => S.ResumePoints.Count;

    public void Shutdown() { _timer.Stop(); _uiTimer.Stop(); _settings.Changed -= OnSettingsChanged; }

    public string Clock => StreamLoaded && DurationMs <= 0 ? $"{Format(_stream.Active ? _player.Time : 0)} / --:--" : TimeFormat.Clock(_player.Time, _player.Length, Pb.ShowTimeLeft);
    /// <summary>Clicking the time switches between the total length and the time left, and is remembered.</summary>
    public void ToggleClock()
    {
        Pb.ShowTimeLeft = !Pb.ShowTimeLeft;
        _settings.Save();
        OnPropertyChanged(nameof(Clock));
    }
    public int Volume
    {
        get => _volume;
        set
        {
            value = VolumeBoost.Clamp(value, ExtraLoud);     // every slider, key and wheel path ends here
            bool wasBoosted = IsBoosted;
            _player.Volume = value;
            if (!SetProperty(ref _volume, value)) return;
            OnPropertyChanged(nameof(IsBoosted)); OnPropertyChanged(nameof(IsHighBoost));
            OnPropertyChanged(nameof(GainText)); OnPropertyChanged(nameof(VolumeTip));
            if (IsBoosted && !wasBoosted) Status = VolumeBoost.Describe(value);
            if (_settings.Current.Session.Volume != value) { _settings.Current.Session.Volume = value; _settings.Save(); }
        }
    }
    public bool ExtraLoud
    {
        get => _settings.Current.Session.ExtraLoud;
        set
        {
            if (_settings.Current.Session.ExtraLoud == value) return;
            _settings.Current.Session.ExtraLoud = value;
            if (!value && _volume > VolumeBoost.NormalMax) Volume = VolumeBoost.NormalMax;   // before the slider range shrinks
            _settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(MaxVolume)); OnPropertyChanged(nameof(VolumeTip));
            Status = value ? "Extra Loud on: up to 800%. Warning: distortion, clipping and dangerously loud sound are possible" : "Extra Loud off: maximum 400%";
        }
    }
    public int MaxVolume => VolumeBoost.MaxFor(ExtraLoud);
    public string GainText => VolumeBoost.GainText(_volume);
    public string VolumeTip => $"Volume {_volume}%  |  Gain {GainText}. 100% is normal, maximum {MaxVolume}%.";
    public bool IsBoosted => _volume > VolumeBoost.Nominal;
    public bool IsHighBoost => _volume > 200;
    public double Speed { get => _speed; set { SetProperty(ref _speed, value); _player.Rate = (float)value; } }
    private static string Format(long ms) => TimeFormat.Format(ms);   // hours keep counting past 24: 25:15:30, never wraps
    public static string FormatTime(long ms) => Format(ms);

    public void Add(IEnumerable<string> paths)
    {
        var files = paths.Where(File.Exists).ToList();
        string? firstNew = files.FirstOrDefault(p => IndexOfPath(p) < 0);
        string? existing = files.FirstOrDefault(p => IndexOfPath(p) >= 0);
        string? targetPath = firstNew ?? existing;
        // Ask first, edit the playlist afterwards: cancelling the resume prompt leaves the playlist and the current playback alone.
        StartPlan? plan = null;
        if (targetPath != null && Pb.AutoPlayOnOpen)
        {
            plan = Plan(targetPath, ResumeIntent.Policy);
            if (plan == null) { Status = "Canceled"; return; }
        }
        if (files.Any(p => IndexOfPath(p) < 0)) BeforeListEdit?.Invoke();
        int first = Playlist.Count;
        foreach (var p in files)
        {
            if (Playlist.Any(m => string.Equals(m.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            Playlist.Add(new MediaItem(p));
        }
        int added = Playlist.Count - first;
        if (added > 0)
        {
            int mode = _settings.Current.Playlist.OpenPanelBehavior;       // 0 leave as is, 1 when several files, 2 always
            if (mode == 2 || (mode == 1 && added > 1)) ShowPlaylist = true;
        }
        int target = added > 0 ? first : existing != null ? IndexOfPath(existing) : -1;
        if (target < 0) return;
        if (plan != null) Begin(target, plan);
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

    /// <summary>Starts the playlist item at <paramref name="i"/>. <c>resume: true</c> applies the Resume preference (a manual open or Play); <c>false</c> never resumes (next / previous).</summary>
    public void Start(int i, bool resume = false) => Start(i, resume ? ResumeIntent.Policy : ResumeIntent.None);

    public void Start(int i, ResumeIntent intent)
    {
        if (i < 0 || i >= Playlist.Count) return;
        var item = Playlist[i];
        if (ProtectedUrl.IsLocked(item.Path)) { Status = ProtectedUrl.Help; return; }
        if (item.IsNetwork) { Begin(i, new StartPlan(null, false, null)); return; }
        if (!File.Exists(item.Path)) { Status = "File not found: " + item.Name; return; }
        var plan = Plan(item.Path, intent);
        if (plan == null) { Status = "Canceled"; return; }
        int idx = Playlist.IndexOf(item);                                  // the list can change while a dialog is open
        if (idx >= 0) Begin(idx, plan);
    }

    private void Begin(int i, StartPlan plan)
    {
        if (i < 0 || i >= Playlist.Count) return;
        SavePosition(CheckpointReason.MediaChange);                        // where the previous file was left
        DropLoop();                                                        // loop points belong to one playback only
        var item = Playlist[i];
        if (item.IsNetwork) { BeginStream(i, item); return; }
        if (!File.Exists(item.Path)) { Status = "File not found: " + item.Name; return; }
        _sourceGen++; _stream.Reset(); PlayingStreamUrl = null;
        string norm = ResumeRules.NormalizePath(item.Path);
        _index = i;
        _startTick = Environment.TickCount64;
        _lastPointTick = _startTick;
        Selected = item;
        CancelResume(); _pendingSeekMs = null; _seekTries = 0;
        Status = item.Name;
        if (plan.ClearRecord && S.ClearResume(norm)) { _settings.Save(); ResumeChanged?.Invoke(); }

        // State of the file that is about to play. Reset in one place so nothing of the previous file leaks into this one.
        _playingPath = norm; _playingFile = plan.File;
        PlayingChanged?.Invoke(norm);
        _suppressedPath = null; _completedFlag = false; _naturalProgress = false;
        _seekCheckpointDue = 0; _lastUserSeekTick = _startTick;
        _lastCpPath = null; _lastCpTimeMs = -1; _lastTimeMs = 0; _lastLenMs = 0;
        if (plan.Resume != null)
        {
            _pending = new PendingResume { Gen = _resumeGen, Point = plan.Resume, CreatedTick = _startTick };
            Status = "Resuming " + item.Name + " at " + Format(plan.Resume.TimeMs > 0 ? plan.Resume.TimeMs : (long)(plan.Resume.Position * ResumeRules.SavedDuration(plan.Resume)));
        }
        if (_settings.Current.General.RememberLastMedia) { _settings.Current.Session.LastMediaPath = item.Path; _settings.Save(); }
        Opened?.Invoke(item.Path);
        _player.Play(item.Path);
        _apply = true;
    }

    // ---------------------------------------------------------------- Phase 4B: network streams
    private void BeginStream(int i, MediaItem item)
    {
        _sourceGen++;
        _index = i;
        _startTick = Environment.TickCount64;
        CancelResume(); _pendingSeekMs = null; _seekTries = 0; _seekCheckpointDue = 0;
        _playingPath = null; _playingFile = null; _suppressedPath = null;
        _completedFlag = false; _naturalProgress = false;
        _stream.Start(_startTick);
        PlayingStreamUrl = item.Path;
        Selected = item;
        Status = "Connecting to " + item.Name + "...";
        Opened?.Invoke(item.Path);
        PlayingChanged?.Invoke("");
        try { _player.PlayStream(item.Path); }
        catch { OnStreamFailed(); return; }                  // the exception text could contain the address, so it is not shown
        _apply = true;
        OnPropertyChanged(nameof(Clock));
    }

    private string StreamName => Selected is { IsNetwork: true } s ? s.Name : PlayingStreamUrl is { } u ? MediaSource.DisplayName(u) : "stream";

    private void ChangeStream(Action change)
    {
        if (!_stream.Active) return;
        var (before, percent) = (_stream.State, _stream.BufferPercent);
        change();
        if (_stream.State == before && (before != StreamState.Buffering || percent == _stream.BufferPercent)) return;
        Status = _stream.State switch
        {
            StreamState.Buffering => $"Buffering {StreamName}... {_stream.BufferPercent}%",
            StreamState.Playing => "Playing " + StreamName,
            StreamState.Paused => "Paused: " + StreamName,
            _ => Status,
        };
    }

    private void TrackStream(long now)
    {
        _stream.Progress(_player.Time, _player.Length);
        if (!_stream.CheckTimeout(now)) return;
        _sourceGen++;
        DropLoop();
        _player.Stop();
        Status = "Connection timed out: " + StreamName;
        PlayingStreamUrl = null;
    }

    private void OnStreamFailed()
    {
        DropLoop();
        _stream.OnFailed();
        PlayingStreamUrl = null;
        Status = "Connection failed: " + StreamName + " (check the address, network, sign-in and format)";
    }

    private void OnStreamEnded()
    {
        if (!_stream.Active) return;
        var name = StreamName;
        var end = _stream.OnEnded();
        PlayingStreamUrl = null;
        // No automatic retries: a stream that never started or was cut off stops here, even with Repeat on.
        if (end == StreamEnd.NeverStarted) { Status = "Couldn't play the stream: " + name; return; }
        if (end == StreamEnd.Dropped) { Status = "Stream ended unexpectedly: " + name; return; }
        Status = "Stream ended: " + name;
        GoNext(true);
    }

    public void AddSubtitle(string path) => Status = _player.AddSubtitle(path) ? "Subtitle added" : "Play a video first";
    public void Snapshot(string path) => Status = _player.Snapshot(path) ? "Snapshot saved" : "Snapshot failed";

    [RelayCommand] private void PlayPause()
    {
        if (StreamLoaded)
        {
            if (_stream.State == StreamState.Connecting) Status = "Still connecting... press Stop to cancel";
            else if (_stream.Active) _player.TogglePause();
            else Start(Selected == null ? 0 : Playlist.IndexOf(Selected), ResumeIntent.Policy);    // ended, failed or stopped: connect again
            return;
        }
        if (_player.IsPlaying) { Checkpoint(CheckpointReason.Pause); _player.TogglePause(); }
        else if (_player.Time > 0 && _player.Position < 0.999f) _player.TogglePause();
        else Start(Math.Max(_index, 0), ResumeIntent.Policy);
    }
    /// <summary>Raised when CC is pressed on a local file that has no subtitle track at all.</summary>
    public event Action<string>? SubtitleSearchRequested;
    /// <summary>Raised with the new path whenever another local file or a stream starts.</summary>
    public event Action<string>? PlayingChanged;

    [RelayCommand] private void ToggleSubtitles()
    {
        if ((_player.IsPlaying || _player.Length > 0) && !_player.SubtitleTracks.Any(t => t.Id >= 0))
        {
            if (StreamLoaded) { Status = "No subtitle tracks (online search works with local video files only)"; return; }
            if (_playingPath is { } path && SubtitleSearchRequested != null) { SubtitleSearchRequested(path); return; }
        }
        Status = _player.ToggleSubtitles();
    }
    [RelayCommand] private void Stop()
    {
        DropLoop();
        if (StreamLoaded)
        {
            _sourceGen++; _stream.Stop(); PlayingStreamUrl = null; _pendingSeekMs = null;
            _player.Stop();                                  // saved positions of local files are left alone
            Status = "Stopped";
            return;
        }
        // Stop means "I'm done with this file": by default it forgets where it was, so it starts from the beginning next time.
        // With "keep the position when stopping" (Preferences > Playback) the position is kept instead.
        if (Pb.KeepResumeOnStop) Checkpoint(CheckpointReason.Stop);
        else
        {
            bool changed = _playingPath != null && S.ClearResume(_playingPath);
            if (Selected != null && S.ClearResume(Selected.Path)) changed = true;
            if (changed) ResumeChanged?.Invoke();
            _settings.Save();
        }
        CancelResume(); _pendingSeekMs = null;
        _seekCheckpointDue = 0;
        _sourceGen++;                                        // an end event already queued must not start the next track
        _player.Stop();
        _playingPath = null; _playingFile = null; _naturalProgress = false; _completedFlag = false;
    }
    [RelayCommand] private void Next() => GoNext(false);
    [RelayCommand] private void Previous() => Start((Selected == null ? 0 : Playlist.IndexOf(Selected)) - 1);
    [RelayCommand] private void Mute() => _player.Mute = !_player.Mute;
    [RelayCommand] private void VolumeStep(string d) { Volume += int.Parse(d); Status = VolumeBoost.Describe(Volume); }
    [RelayCommand] private void SetSpeed(string s) => Speed = double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    [RelayCommand] private void TogglePlaylist() => ShowPlaylist = !ShowPlaylist;
    [RelayCommand] private void SeekForward() => SeekBy(Pb.SeekForwardSeconds);
    [RelayCommand] private void SeekBackward() => SeekBy(-Pb.SeekBackwardSeconds);
    [RelayCommand] private void SeekForwardShort() => SeekBy(Pb.ShortSeekForwardSeconds);
    [RelayCommand] private void SeekBackwardShort() => SeekBy(-Pb.ShortSeekBackwardSeconds);

    public void StepFrame()
    {
        if (!HasLoadedMedia || !CanSeek) { Status = "Play a video first to step through frames"; return; }
        _player.NextFrame();
        Status = "Next frame";
    }

    public void StepSpeed(int direction)
    {
        var choices = PlaybackSettings.SpeedChoices;
        Speed = direction == 0 ? 1 : direction > 0
            ? choices.Where(c => c > Speed + 0.001).DefaultIfEmpty(choices[^1]).First()
            : choices.Where(c => c < Speed - 0.001).DefaultIfEmpty(choices[0]).Last();
        Status = "Speed " + Speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
    }

    public void SeekBy(int seconds)
    {
        long length = _player.Length;
        if (length <= 0) { Status = "Nothing to seek in"; return; }
        if (!CanSeek) { Status = "This stream can't be seeked"; return; }
        long target = Math.Clamp(_player.Time + seconds * 1000L, 0, Math.Max(0, length - 500));
        Position = target / (double)length;
        Status = (seconds > 0 ? "Forward " : "Back ") + Math.Abs(seconds) + " s";
    }

    /// <summary>Forgets every saved resume position (Preferences > Playback, Continue Watching). Bookmarks, history and playlists are not touched.</summary>
    public void ClearResumePoints()
    {
        S.ClearAllResume();
        if (_playingPath != null) _suppressedPath = _playingPath;          // the file that is playing must not reappear a moment later
        _settings.Save();
        ResumeChanged?.Invoke();
        Status = "Saved resume positions cleared";
    }
}
