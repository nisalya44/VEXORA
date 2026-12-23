using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

public partial class TrackOption : ObservableObject
{
    public int Id { get; }
    public string Name { get; }
    [ObservableProperty] private bool isActive;
    public TrackOption(int id, string name) { Id = id; Name = name; }
    public string Label => Id < 0 ? "Disable" : $"{Name}  (id {Id})";
}

public partial class DeviceOption : ObservableObject
{
    public string Id { get; }
    public string Name { get; }
    [ObservableProperty] private bool isActive;
    public DeviceOption(string id, string name) { Id = id; Name = name; }
}

public partial class EqBand : ObservableObject
{
    private readonly Action<EqBand> _changed;
    public string Label { get; }
    [ObservableProperty] private float gain;
    public EqBand(string label, Action<EqBand> changed) { Label = label; _changed = changed; }
    partial void OnGainChanged(float value) => _changed(this);
}

/// <summary>Audio tracks, equalizer, output device, subtitle tracks/style and both sync delays. Talks to the player only through IPlayer.</summary>
public partial class AvManager : ObservableObject
{
    private readonly IPlayer _player;
    private readonly SettingsService _settings;
    private readonly MainViewModel _vm;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _eqTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly DispatcherTimer _trackTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _channelTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _channelTries;
    private readonly List<string> _external = new();
    /// <summary>Subtitle files the user added to the current media (read-only view, for Media Information).</summary>
    public IReadOnlyList<string> ExternalSubtitles => _external;
    private AppSettings _s => _settings.Current;   // the one shared settings object; Phase 2E sections live in it too
    private bool _suppress, _keepState, _deviceActive;
    private (int Audio, int Sub)? _restore;
    private static readonly float[] FallbackBands = { 60, 170, 310, 600, 1000, 3000, 6000, 12000, 14000, 16000 };

    public ObservableCollection<TrackOption> AudioTracks { get; } = new();
    public ObservableCollection<TrackOption> SubtitleTracks { get; } = new();
    public ObservableCollection<DeviceOption> Devices { get; } = new();
    public ObservableCollection<EqBand> Bands { get; } = new();
    public ObservableCollection<string> Presets { get; } = new();

    [ObservableProperty] private bool eqEnabled;
    [ObservableProperty] private float preamp;
    [ObservableProperty] private int selectedPreset = -1;
    [ObservableProperty] private long audioDelayMs;
    [ObservableProperty] private long subtitleDelayMs;

    public AvManager(MainViewModel vm, IPlayer player, SettingsService settings)
    {
        _vm = vm; _player = player; _settings = settings;
        _eqTimer.Tick += (_, _) => { _eqTimer.Stop(); ApplyEqNow(); };
        _trackTimer.Tick += (_, _) => { _trackTimer.Stop(); RefreshTracks(); };
        _channelTimer.Tick += (_, _) => ReapplyChannelMode();
        // LibVLC raises these on its own threads: hop to the UI thread and coalesce bursts.
        player.MediaStarted += () => _ui.BeginInvoke(OnMediaStarted);
        player.TracksChanged += () => _ui.BeginInvoke(() => { _trackTimer.Stop(); _trackTimer.Start(); ScheduleChannelMode(); });
        player.DevicesChanged += () => _ui.BeginInvoke(RefreshDevices);
    }

    public SubtitleStyle Style => _s.Subtitle;
    public string? PreferredDevice => _s.AudioDevice;
    private string Status { set => _vm.Status = value; }
    private bool HasMedia => _player.IsPlaying || _player.Length > 0;

    // ---------- load / save ----------
    public void Load()
    {
        _player.SubtitleStyle = _s.Subtitle.Clone();

        var freqs = _player.EqBandFrequencies;
        for (int i = 0; i < EqSettings.BandCount; i++)
        {
            float f = i < freqs.Count ? freqs[i] : FallbackBands[i];
            Bands.Add(new EqBand(f >= 1000 ? $"{f / 1000:0.#} kHz" : $"{f:0} Hz", OnBand));
        }
        foreach (var n in _player.EqPresets) Presets.Add(n);

        _suppress = true;
        EqEnabled = _s.Eq.Enabled;
        Preamp = _s.Eq.Preamp;
        for (int i = 0; i < Bands.Count; i++) Bands[i].Gain = _s.Eq.Gains[i];
        SelectedPreset = _s.Eq.Preset < Presets.Count ? _s.Eq.Preset : -1;
        _suppress = false;
        if (SelectedPreset != _s.Eq.Preset) _s.Eq.Preset = SelectedPreset;
        OnPropertyChanged(nameof(PresetLabel));
        ApplyEqNow();
        RefreshDevices();
        RefreshTracks();
    }

    private void Save() => _settings.Save();
    /// <summary>Stops pending timers. The settings file itself is written by SettingsService.Flush.</summary>
    public void Flush() { _eqTimer.Stop(); _trackTimer.Stop(); _channelTimer.Stop(); }

    /// <summary>Re-reads equalizer, output device and subtitle style from the shared settings (after a backup import or reset) and applies them.</summary>
    public void ReloadFromSettings()
    {
        _player.SubtitleStyle = _s.Subtitle.Clone();
        _suppress = true;
        EqEnabled = _s.Eq.Enabled;
        Preamp = _s.Eq.Preamp;
        for (int i = 0; i < Bands.Count && i < _s.Eq.Gains.Length; i++) Bands[i].Gain = _s.Eq.Gains[i];
        SelectedPreset = _s.Eq.Preset < Presets.Count ? _s.Eq.Preset : -1;
        _suppress = false;
        OnPropertyChanged(nameof(PresetLabel));
        ApplyEqNow();
        _deviceActive = false;
        RefreshDevices();
        ScheduleChannelMode();
    }

    // ---------- media lifecycle ----------
    private void OnMediaStarted()
    {
        if (_keepState)   // re-opened only to apply a subtitle style: put sync and external subtitles back
        {
            _keepState = false;
            if (AudioDelayMs != 0) _player.AudioDelayMs = AudioDelayMs;
            if (SubtitleDelayMs != 0) _player.SubtitleDelayMs = SubtitleDelayMs;
            foreach (var p in _external) _player.AddSubtitle(p);
        }
        else
        {
            _external.Clear(); _restore = null;     // LibVLC resets both delays whenever the media changes
            AudioDelayMs = 0; SubtitleDelayMs = 0;
        }
        if (_s.Eq.Enabled) ApplyEqNow();
        RefreshDevices();
        _trackTimer.Stop(); _trackTimer.Start();
        ScheduleChannelMode();
    }

    // ---------- tracks ----------
    public void RefreshTracks()
    {
        Fill(AudioTracks, _player.AudioTracks, _player.AudioTrack);
        Fill(SubtitleTracks, _player.SubtitleTracks, _player.SubtitleTrack);
        if (_restore is { } r && AudioTracks.Any(t => t.Id == r.Audio) && SubtitleTracks.Any(t => t.Id == r.Sub))
        {
            _restore = null;
            if (_player.AudioTrack != r.Audio) _player.SetAudioTrack(r.Audio);
            if (_player.SubtitleTrack != r.Sub) _player.SetSubtitleTrack(r.Sub);
            Fill(AudioTracks, _player.AudioTracks, _player.AudioTrack);
            Fill(SubtitleTracks, _player.SubtitleTracks, _player.SubtitleTrack);
        }
        OnPropertyChanged(nameof(AudioSummary));
        OnPropertyChanged(nameof(SubtitleSummary));
    }

    private static void Fill(ObservableCollection<TrackOption> col, IReadOnlyList<TrackInfo> src, int active)
    {
        col.Clear();
        foreach (var t in src) col.Add(new TrackOption(t.Id, t.Name) { IsActive = t.Id == active });
    }

    private static string Summary(ObservableCollection<TrackOption> c, string kind)
    {
        int n = c.Count(t => t.Id >= 0);
        if (n == 0) return $"No {kind} tracks in this media";
        var a = c.FirstOrDefault(t => t.IsActive);
        return $"{n} {kind} track{(n == 1 ? "" : "s")} - active: {(a == null ? "none" : a.Id < 0 ? "disabled" : a.Name)}";
    }
    public string AudioSummary => Summary(AudioTracks, "audio");
    public string SubtitleSummary => Summary(SubtitleTracks, "subtitle");

    public void SelectAudio(int id)
    {
        _restore = null;
        Status = _player.SetAudioTrack(id) ? (id < 0 ? "Audio disabled" : "Audio track changed") : "Could not switch audio track";
        RefreshTracks();
    }
    public void SelectDefaultAudio()
    {
        var first = AudioTracks.FirstOrDefault(t => t.Id >= 0);
        if (first == null) { Status = "No audio tracks"; return; }
        SelectAudio(first.Id);
    }
    public void SelectSubtitle(int id)
    {
        _restore = null;
        Status = _player.SetSubtitleTrack(id) ? (id < 0 ? "Subtitles off" : "Subtitle track changed") : "Could not switch subtitle track";
        RefreshTracks();
    }
    public void CycleAudio()
    {
        RefreshTracks();
        var real = AudioTracks.Where(t => t.Id >= 0).ToList();
        if (real.Count == 0) { Status = "No audio tracks"; return; }
        if (real.Count == 1) { Status = "Only one audio track"; return; }
        int i = real.FindIndex(t => t.IsActive);
        var next = real[(i + 1) % real.Count];
        SelectAudio(next.Id);
        Status = "Audio: " + next.Name;
    }
    public void CycleSubtitle()
    {
        RefreshTracks();
        if (!SubtitleTracks.Any(t => t.Id >= 0)) { Status = "No subtitle tracks"; return; }
        int i = SubtitleTracks.ToList().FindIndex(t => t.IsActive);
        var next = SubtitleTracks[(i + 1) % SubtitleTracks.Count];
        SelectSubtitle(next.Id);
        Status = next.Id < 0 ? "Subtitles off" : "Subtitles: " + next.Name;
    }
    public bool AddSubtitleFile(string path)
    {
        bool ok = _player.AddSubtitle(path);
        Status = ok ? "Subtitle added" : "Play a video first";
        if (ok) { _external.Add(path); _trackTimer.Stop(); _trackTimer.Start(); }
        return ok;
    }

    // ---------- equalizer ----------
    public string PresetLabel =>
        !EqEnabled ? "Equalizer off"
        : SelectedPreset >= 0 && SelectedPreset < Presets.Count ? Presets[SelectedPreset]
        : _s.Eq.Preamp == 0 && _s.Eq.Gains.All(g => g == 0) ? "Flat" : "Custom";

    partial void OnEqEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(PresetLabel));
        if (_suppress) return;
        _s.Eq.Enabled = value; ApplyEqNow(); Save();
    }
    partial void OnPreampChanged(float value)
    {
        if (_suppress) return;
        _s.Eq.Preamp = value; MarkCustom(); ScheduleEq();
    }
    partial void OnSelectedPresetChanged(int value)
    {
        OnPropertyChanged(nameof(PresetLabel));
        if (_suppress || value < 0) return;
        var p = _player.EqPreset(value);
        if (p == null) { Status = "Preset unavailable"; return; }
        _suppress = true;
        Preamp = p.Preamp;
        for (int i = 0; i < Bands.Count; i++) Bands[i].Gain = p.Gains[i];
        _suppress = false;
        _s.Eq.Preset = value; _s.Eq.Preamp = p.Preamp; _s.Eq.Gains = (float[])p.Gains.Clone();
        if (!EqEnabled) EqEnabled = true; else { ApplyEqNow(); Save(); }
        OnPropertyChanged(nameof(PresetLabel));
    }
    private void OnBand(EqBand b)
    {
        if (_suppress) return;
        int i = Bands.IndexOf(b);
        if (i < 0) return;
        _s.Eq.Gains[i] = b.Gain; MarkCustom(); ScheduleEq();
    }
    private void MarkCustom()
    {
        _s.Eq.Preset = -1;
        _suppress = true; SelectedPreset = -1; _suppress = false;
        OnPropertyChanged(nameof(PresetLabel));
    }
    private void ScheduleEq() { _eqTimer.Stop(); _eqTimer.Start(); Save(); }   // throttle: slider drags fire many changes
    private void ApplyEqNow()
    {
        bool ok = _player.ApplyEqualizer(_s.Eq.Enabled ? _s.Eq : null);
        if (!ok && _s.Eq.Enabled) Status = "Equalizer could not be applied";
    }

    [RelayCommand]
    private void ResetEq()
    {
        _suppress = true;
        foreach (var b in Bands) b.Gain = 0;
        Preamp = 0; SelectedPreset = -1;
        _suppress = false;
        _s.Eq.Gains = new float[EqSettings.BandCount]; _s.Eq.Preamp = 0; _s.Eq.Preset = -1;
        OnPropertyChanged(nameof(PresetLabel));
        ApplyEqNow(); Save();
        Status = "Equalizer reset";
    }

    // ---------- channel mode and speaker routing (Phase 7N) ----------
    public ChannelMode ChannelMode => (ChannelMode)_s.AudioMixer.ChannelMode;
    public AudioMixerSettings Mixer => _s.AudioMixer;
    public bool RoutingAvailable => _player.RoutingAvailable;
    public bool RoutingNeedsRestart =>
        _player.RoutingAvailable && string.Join(' ', _s.AudioMixer.RemapArguments()) != _player.ActiveRouting;

    public void SelectChannelMode(ChannelMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == ChannelMode) return;
        _s.AudioMixer.ChannelMode = (int)mode;
        Save();
        _channelTimer.Stop();
        if (mode == ChannelMode.Original) { RestoreOriginalChannels(); return; }
        if (!HasMedia) { Status = "Channel mode saved - it applies when audio plays"; return; }
        if (_player.SetChannelMode(mode)) Status = "Channel mode changed";
        else { Status = "This audio does not accept that channel mode yet"; ScheduleChannelMode(); }
    }

    // LibVLC 3 has no value for "back to automatic", but it starts every newly opened media that way.
    private void RestoreOriginalChannels()
    {
        if (HasMedia)
        {
            _restore = (_player.AudioTrack, _player.SubtitleTrack);
            _keepState = true;
            if (_player.ReopenWithSubtitleStyle()) { Status = "Original channels restored (media re-opened at the same position)"; return; }
            _keepState = false; _restore = null;
        }
        Status = "Original channels apply from the next media";
    }

    public void SaveRouting(Speaker input, Speaker output)
    {
        _s.AudioMixer.Routing[(int)input] = (int)output;
        _s.AudioMixer.Sanitize(); Save();
    }
    public void SaveRoutingNormalize(bool value) { _s.AudioMixer.Normalize = value; Save(); }

    public void ResetMixer()
    {
        _s.AudioMixer.Routing = AudioMixerSettings.Identity();
        _s.AudioMixer.Normalize = true;
        Save();
        SelectChannelMode(ChannelMode.Original);
    }

    // The audio output appears a moment after playback starts and forgets the mode for each new media, so retry briefly.
    private void ScheduleChannelMode()
    {
        _channelTimer.Stop();
        _channelTries = 0;
        if (ChannelMode != ChannelMode.Original) _channelTimer.Start();
    }
    private void ReapplyChannelMode()
    {
        var wanted = ChannelMode;
        if (wanted == ChannelMode.Original || ++_channelTries > 12) { _channelTimer.Stop(); return; }
        if (_player.ChannelMode != wanted) _player.SetChannelMode(wanted);
    }

    // ---------- output device ----------
    public void RefreshDevices()
    {
        var list = _player.AudioDevices;
        var cur = _player.CurrentAudioDevice;
        var pref = _s.AudioDevice;
        if (pref != null && list.Count > 0)
        {
            bool present = list.Any(d => string.Equals(d.Id, pref, StringComparison.OrdinalIgnoreCase));
            if (present && !_deviceActive) { _deviceActive = _player.SetAudioDevice(pref); if (_deviceActive) Status = "Audio device restored"; }
            else if (!present && _deviceActive)
            {
                _deviceActive = false;
                _player.SetAudioDevice(list.FirstOrDefault(d => d.Id.Length == 0)?.Id ?? "");
                Status = "Audio device unavailable - using the default output";
            }
        }
        var shown = _deviceActive ? pref : cur;
        Devices.Clear();
        foreach (var d in list) Devices.Add(new DeviceOption(d.Id, d.Name) { IsActive = string.Equals(d.Id, shown, StringComparison.OrdinalIgnoreCase) });
    }

    public void SelectDevice(string? id)   // null = automatic / default
    {
        if (id == null)
        {
            _s.AudioDevice = null; _deviceActive = false;
            bool ok = _player.SetAudioDevice(Devices.FirstOrDefault(d => d.Id.Length == 0)?.Id ?? "");
            Status = ok ? "Audio output: automatic" : "Could not switch to the default device";
        }
        else if (!Devices.Any(d => d.Id == id)) { Status = "That device is no longer available"; }
        else
        {
            bool ok = _player.SetAudioDevice(id);
            if (ok) { _s.AudioDevice = id; _deviceActive = true; }
            Status = ok ? "Audio output changed" : "Could not switch audio device";
        }
        Save(); RefreshDevices();
    }

    // ---------- synchronization (milliseconds in the UI, microseconds inside LibVLC) ----------
    public string AudioDelayText => Fmt(AudioDelayMs);
    public string SubtitleDelayText => Fmt(SubtitleDelayMs);
    private static string Fmt(long ms) => ms == 0 ? "0 ms" : ms.ToString("+0;-0", CultureInfo.InvariantCulture) + " ms";
    partial void OnAudioDelayMsChanged(long value) => OnPropertyChanged(nameof(AudioDelayText));
    partial void OnSubtitleDelayMsChanged(long value) => OnPropertyChanged(nameof(SubtitleDelayText));

    public void SetAudioDelay(long ms)
    {
        if (!HasMedia) { Status = "Play something first"; return; }
        _player.AudioDelayMs = Math.Clamp(ms, -60000, 60000);
        AudioDelayMs = _player.AudioDelayMs;          // show what LibVLC actually accepted
        Status = "Audio delay " + Fmt(AudioDelayMs);
    }
    public void SetSubtitleDelay(long ms)
    {
        if (!HasMedia) { Status = "Play something first"; return; }
        _player.SubtitleDelayMs = Math.Clamp(ms, -60000, 60000);
        SubtitleDelayMs = _player.SubtitleDelayMs;
        Status = "Subtitle delay " + Fmt(SubtitleDelayMs);
    }
    public void AdjustAudioDelay(long d) => SetAudioDelay(AudioDelayMs + d);
    public void AdjustSubtitleDelay(long d) => SetSubtitleDelay(SubtitleDelayMs + d);
    public void ResetSync() { SetAudioDelay(0); SetSubtitleDelay(0); if (HasMedia) Status = "Synchronization reset"; }

    [RelayCommand] private void AudioDelayStep(string ms) => AdjustAudioDelay(long.Parse(ms, CultureInfo.InvariantCulture));
    [RelayCommand] private void SubtitleDelayStep(string ms) => AdjustSubtitleDelay(long.Parse(ms, CultureInfo.InvariantCulture));
    [RelayCommand] private void ResetAudioDelay() => SetAudioDelay(0);
    [RelayCommand] private void ResetSubtitleDelay() => SetSubtitleDelay(0);
    [RelayCommand] private void ResetAllSync() => ResetSync();

    // ---------- subtitle appearance ----------
    /// <summary>Saves the style and, if media is open, re-opens it at the same position so LibVLC's text renderer picks it up.</summary>
    public void ApplyStyle(SubtitleStyle style)
    {
        _s.Subtitle = style.Clone();
        _player.SubtitleStyle = style.Clone();
        Save();
        if (HasMedia)
        {
            _restore = (_player.AudioTrack, _player.SubtitleTrack);
            _keepState = true;
            if (_player.ReopenWithSubtitleStyle()) { Status = "Subtitle style applied (video re-opened at the same position)"; return; }
            _keepState = false; _restore = null;
        }
        Status = "Subtitle style saved - it applies to the next video";
    }
}
