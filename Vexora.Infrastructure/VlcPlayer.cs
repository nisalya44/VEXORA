using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using Vexora.Core;
namespace Vexora.Infrastructure;

public sealed class VlcPlayer : IPlayer
{
    private readonly LibVLC _vlc;
    public MediaPlayer Native { get; }
    public event Action? Ended;
    public event Action? Failed;
    public event Action? MediaStarted;
    public event Action? TracksChanged;
    public event Action? DevicesChanged;
    public event Action? ReadyChanged;
    public event Action<float>? BufferingChanged;
    public event Action? PausedChanged;
    private bool _isStream;
    private IntPtr _expectedMedia;      // native handle of the media passed to the latest Play(); used to ignore stale state of an older file
    private int _lastSpu = -1;
    private string? _path;
    private float? _resume;
    private Equalizer? _eq;
    private List<float>? _bands;
    private List<string>? _presets;

    public SubtitleStyle SubtitleStyle { get; set; } = new();

    private readonly Func<EngineSettings> _engine;
    private readonly Func<bool> _lowEnd;

    public VlcPlayer(Func<EngineSettings>? engine = null, Func<VideoSettings>? video = null,
                     Func<AudioMixerSettings>? mixer = null, Func<bool>? lowEnd = null)
    {
        _engine = engine ?? (() => new EngineSettings());
        _lowEnd = lowEnd ?? (() => false);
        LibVLCSharp.Shared.Core.Initialize();
        string[] basic = { "--no-snapshot-preview", "--no-osd" };
        var audio = basic.Concat(_engine().StartupArguments()).ToArray();
        var hdr = video?.Invoke().HdrStartupArguments() ?? new List<string>();
        LibVLC? vlc = null;
        RoutingAvailable = AudioMixerSettings.RemapPluginExists(AppContext.BaseDirectory);
        var routing = RoutingAvailable ? mixer?.Invoke() : null;
        if (routing is { HasCustomRouting: true })
        {
            var routed = basic.Concat(_engine().StartupArguments(routing)).ToArray();
            if (hdr.Count > 0) try { vlc = new LibVLC(routed.Concat(hdr).ToArray()); } catch (VLCException) { }
            if (vlc is null) try { vlc = new LibVLC(routed); } catch (VLCException) { }   // refused: original routing
            if (vlc is not null) ActiveRouting = string.Join(' ', routing.RemapArguments());
        }
        if (vlc is null && hdr.Count > 0) try { vlc = new LibVLC(audio.Concat(hdr).ToArray()); } catch (VLCException) { }   // refused: carry on without it
        if (vlc is null) try { vlc = new LibVLC(audio); } catch (VLCException) { vlc = new LibVLC(basic); }   // a refused option must never stop VEXORA from starting
        _vlc = vlc;
        // LibVLC would otherwise appear as "VLC media player" in the Windows volume mixer. The HTTP agent stays as before.
        var libVer = _vlc.Version.Split(' ')[0];
        _vlc.SetUserAgent("VEXORA", $"VLC/{libVer} LibVLC/{libVer}");
        Native = new MediaPlayer(_vlc) { EnableKeyInput = false, EnableMouseInput = false };
        Native.EndReached += (_, _) => Ended?.Invoke();
        Native.EncounteredError += (_, _) => Failed?.Invoke();
        Native.Playing += OnPlaying;
        Native.Paused += (_, _) => PausedChanged?.Invoke();
        Native.Buffering += (_, e) => BufferingChanged?.Invoke(e.Cache);
        Native.ESAdded += (_, _) => TracksChanged?.Invoke();
        Native.ESDeleted += (_, _) => TracksChanged?.Invoke();
        Native.ESSelected += (_, _) => TracksChanged?.Invoke();
        Native.AudioDevice += (_, _) => DevicesChanged?.Invoke();
        Native.LengthChanged += (_, _) => ReadyChanged?.Invoke();
        Native.SeekableChanged += (_, _) => ReadyChanged?.Invoke();
    }

    /// <summary>
    /// Phase 3D: a media inspector that uses this player's own LibVLC instance (never a second one). It opens a separate, disposable
    /// Media descriptor per file and never touches <see cref="Native"/>, so inspecting a file cannot affect what is playing.
    /// </summary>
    public IMediaInspector CreateMediaInspector() => new VlcMediaInspector(_vlc);

    public IRecordingEngine CreateRecordingEngine() => new VlcRecordingEngine(_vlc);

    /// <summary>Phase 7D: the silent analysis player behind the visualizer, on this player's LibVLC instance.</summary>
    public VlcAudioTap CreateAudioTap() => new(_vlc);
    /// <summary>The silent frame grabber behind the timeline preview.</summary>
    public VlcFramePreview CreateFramePreview() => new(_vlc);

    public bool IsPlaying => Native.IsPlaying;
    public long Time => Math.Max(0, Native.Time);
    public long Length => Math.Max(0, Native.Length);
    public float Position { get => Math.Max(0, Native.Position); set { if (Native.IsSeekable) Native.Position = value; } }
    private int _volume = -1;           // the last value asked for, so rounding to engine steps never shows through
    /// <summary>0-400 %. Above 100 LibVLC amplifies the samples itself (see <see cref="VolumeBoost"/>).</summary>
    public int Volume
    {
        get { int engine = Native.Volume; return _volume >= 0 && engine == VolumeBoost.ToEngine(_volume) ? _volume : VolumeBoost.FromEngine(engine); }
        set { _volume = VolumeBoost.Clamp(value); Native.Volume = VolumeBoost.ToEngine(_volume); }
    }
    public bool Mute { get => Native.Mute; set => Native.Mute = value; }
    public float Rate { set => Native.SetRate(value); }

    /// <summary>
    /// True when the engine's current media is the one most recently passed to Play() and it can be seeked.
    /// While a previous file is still being replaced the handles differ, so a resume can never seek the wrong file.
    /// </summary>
    public bool IsSeekable
    {
        get
        {
            try
            {
                if (_expectedMedia == IntPtr.Zero) return false;
                using var current = Native.Media;       // wraps (and releases) its own reference to the same native media
                return current != null && current.NativeReference == _expectedMedia && Native.IsSeekable;
            }
            catch { return false; }
        }
    }

    public bool SeekToTime(long ms)
    {
        try
        {
            if (!IsSeekable) return false;
            long length = Native.Length;
            if (length <= 0) return false;
            Native.Time = Math.Clamp(ms, 0, Math.Max(0, length - 500));    // exact timestamp, never into the last half second
            return true;
        }
        catch { return false; }
    }

    public void Play(string path) => Open(path, stream: false);

    public void PlayStream(string url) => Open(url, stream: true);

    private void Open(string source, bool stream)
    {
        _path = source; _isStream = stream; _resume = null;
        using var media = stream
            ? new Media(_vlc, MediaSource.EngineLocation(source), FromType.FromLocation)
            : new Media(_vlc, source, FromType.FromPath);
        AddStyleOptions(media);
        foreach (var option in _engine().MediaOptions(_lowEnd())) media.AddOption(option);
        _expectedMedia = media.NativeReference;
        Native.Play(media);
    }

    // Raised on LibVLC's thread, so never call back into LibVLC from here directly.
    private void OnPlaying(object? sender, EventArgs e)
    {
        MediaStarted?.Invoke();
        ReadyChanged?.Invoke();
        if (_resume is float p)
        {
            _resume = null;
            if (p > 0.001f) _ = Task.Run(async () => { await Task.Delay(300); try { if (Native.IsSeekable) Native.Position = p; } catch { } });
        }
    }

    public void NextFrame() => Native.NextFrame();
    public void TogglePause() => Native.Pause();
    public void Stop() => Native.Stop();
    public bool AddSubtitle(string path) => Native.AddSlave(MediaSlaveType.Subtitle, new Uri(path).AbsoluteUri, true);
    public bool Snapshot(string path) => Native.TakeSnapshot(0, path, 0, 0);
    public string ToggleSubtitles()
    {
        if (Native.Spu >= 0) { _lastSpu = Native.Spu; Native.SetSpu(-1); return "Subtitles off"; }
        int? id = _lastSpu >= 0 ? _lastSpu : Native.SpuDescription.Where(t => t.Id >= 0).Select(t => (int?)t.Id).FirstOrDefault();
        if (id is null) return "No subtitle tracks";
        Native.SetSpu(id.Value);
        return "Subtitles on";
    }

    // ---- tracks ----
    private static IReadOnlyList<TrackInfo> Convert(Func<TrackDescription[]> get)
    {
        try { return get().Select(t => new TrackInfo(t.Id, t.Name ?? "")).ToList(); }
        catch { return Array.Empty<TrackInfo>(); }
    }
    public IReadOnlyList<TrackInfo> AudioTracks => Convert(() => Native.AudioTrackDescription);
    public int AudioTrack => Native.AudioTrack;
    public bool SetAudioTrack(int id) => Native.SetAudioTrack(id);
    public IReadOnlyList<TrackInfo> SubtitleTracks => Convert(() => Native.SpuDescription);
    public int SubtitleTrack => Native.Spu;
    public bool SetSubtitleTrack(int id) { if (id >= 0) _lastSpu = id; return Native.SetSpu(id); }

    // ---- delays: LibVLC uses microseconds, the app uses milliseconds ----
    public long AudioDelayMs { get => Native.AudioDelay / 1000; set => Native.SetAudioDelay(value * 1000L); }
    public long SubtitleDelayMs { get => Native.SpuDelay / 1000; set => Native.SetSpuDelay(value * 1000L); }

    // ---- equalizer ----
    public IReadOnlyList<float> EqBandFrequencies => _bands ??= ReadEq(e => Enumerable.Range(0, (int)e.BandCount).Select(i => e.BandFrequency((uint)i)).ToList());
    public IReadOnlyList<string> EqPresets => _presets ??= ReadEq(e => Enumerable.Range(0, (int)e.PresetCount).Select(i => e.PresetName((uint)i) ?? $"Preset {i + 1}").ToList());

    private static List<T> ReadEq<T>(Func<Equalizer, List<T>> read)
    {
        try { using var e = new Equalizer(); return read(e); }
        catch { return new List<T>(); }
    }

    public EqSettings? EqPreset(int index)
    {
        try
        {
            using var e = new Equalizer((uint)index);
            var s = new EqSettings { Preset = index, Preamp = e.Preamp };
            for (uint i = 0; i < EqSettings.BandCount && i < e.BandCount; i++) s.Gains[i] = e.Amp(i);
            return s;
        }
        catch { return null; }
    }

    private EqSettings? _userEq;
    private bool _extraLoud;
    /// <summary>Adds the Extra Loud lift on top of the user's equalizer, live.</summary>
    public bool ExtraLoud
    {
        get => _extraLoud;
        set { if (_extraLoud == value) return; _extraLoud = value; ApplyEqualizer(_userEq); }
    }

    public bool ApplyEqualizer(EqSettings? s)
    {
        _userEq = s?.Clone();
        try
        {
            if (_extraLoud) s = Core.ExtraLoud.Apply(s);
            if (s == null || !s.Enabled)
            {
                var ok = Native.UnsetEqualizer();
                _eq?.Dispose(); _eq = null;
                return ok;
            }
            var eq = new Equalizer();
            eq.SetPreamp(s.Preamp);
            for (uint i = 0; i < s.Gains.Length && i < eq.BandCount; i++) eq.SetAmp(s.Gains[i], i);
            bool r = Native.SetEqualizer(eq);
            _eq?.Dispose(); _eq = eq;
            return r;
        }
        catch { return false; }
    }

    // ---- channel mode and routing (Phase 7N) ----
    public bool RoutingAvailable { get; }
    public string ActiveRouting { get; } = "";
    public ChannelMode ChannelMode
    {
        get
        {
            try { var mode = (ChannelMode)(int)Native.Channel; return Enum.IsDefined(mode) ? mode : ChannelMode.Original; }
            catch { return ChannelMode.Original; }
        }
    }
    public bool SetChannelMode(ChannelMode mode)
    {
        if (mode == ChannelMode.Original || !Enum.IsDefined(mode)) return false;
        try { return Native.SetChannel((AudioOutputChannel)(int)mode); }
        catch { return false; }
    }

    // ---- output devices ----
    public IReadOnlyList<AudioDeviceInfo> AudioDevices
    {
        get
        {
            try { return Native.AudioOutputDeviceEnum.Select(d => new AudioDeviceInfo(d.DeviceIdentifier ?? "", d.Description ?? d.DeviceIdentifier ?? "")).ToList(); }
            catch { return Array.Empty<AudioDeviceInfo>(); }
        }
    }
    public string? CurrentAudioDevice { get { try { return Native.OutputDevice; } catch { return null; } } }
    public bool SetAudioDevice(string id) { try { Native.SetOutputDevice(id); return true; } catch { return false; } }

    // ---- subtitle appearance (LibVLC text-renderer options are read when media opens) ----
    private void AddStyleOptions(Media m)
    {
        var s = SubtitleStyle; var d = new SubtitleStyle();
        if (s.FontSize != d.FontSize && s.FontSize > 0) m.AddOption($":freetype-fontsize={s.FontSize}");
        if (!string.Equals(s.Color, d.Color, StringComparison.OrdinalIgnoreCase))
            m.AddOption($":freetype-color={System.Convert.ToInt32(s.Color.TrimStart('#'), 16)}");
        if (s.Bold) m.AddOption(":freetype-bold");
        if (s.Outline != d.Outline) m.AddOption($":freetype-outline-thickness={s.Outline}");
        if (s.Shadow) m.AddOption(":freetype-shadow-opacity=255");
        if (s.BackgroundOpacity > 0) { m.AddOption($":freetype-background-opacity={s.BackgroundOpacity}"); m.AddOption(":freetype-background-color=0"); }
        if (s.Margin > 0) m.AddOption($":sub-margin={s.Margin}");
    }

    public bool ReopenWithSubtitleStyle()
    {
        if (_path == null || Native.Length <= 0) return false;
        float at = Native.Position;
        bool seekable = Native.IsSeekable;
        Open(_path, _isStream);
        _resume = seekable ? at : null;
        return true;
    }

    public void Dispose()
    {
        Ended = null; Failed = null; MediaStarted = null; BufferingChanged = null; PausedChanged = null; TracksChanged = null; DevicesChanged = null; ReadyChanged = null;
        Native.Stop(); _eq?.Dispose(); Native.Dispose(); _vlc.Dispose();
    }
}
