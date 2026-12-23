namespace Vexora.Core;

/// <summary>One playlist or queue entry. <see cref="Path"/> is a local file path or a network URL; <see cref="Title"/> is only used for streams.</summary>
public record MediaItem(string Path, string? Title = null)
{
    public bool IsNetwork => MediaSource.IsNetwork(Path);
    public string Name => Title ?? MediaSource.DisplayName(Path);
    /// <summary>Small label in the playlist: the file type, or the protocol of a stream.</summary>
    public string Kind => IsNetwork ? Path[..Path.IndexOf(':')].ToUpperInvariant() : System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string Location => MediaSource.SafeLocation(Path);
}

public interface IPlayer : IDisposable
{
    bool IsPlaying { get; }
    long Time { get; }
    long Length { get; }
    float Position { get; set; }
    int Volume { get; set; }
    bool ExtraLoud { get; set; }
    bool Mute { get; set; }
    float Rate { set; }
    event Action? Ended;
    event Action? Failed;

    // --- Phase 3C: exact, safe resume ---
    /// <summary>True only when the file passed to the latest <see cref="Play"/> is the one loaded in the engine and it can be seeked. Always false while an older file is still being replaced.</summary>
    bool IsSeekable { get; }
    /// <summary>Seeks to an exact playback time in milliseconds without restarting playback. Returns false when that is not possible right now.</summary>
    bool SeekToTime(long ms);
    /// <summary>Raised when the loaded media started playing, its length became known, or its seekability changed (LibVLC thread).</summary>
    event Action? ReadyChanged;

    void Play(string path);

    // --- Phase 4B: network streams ---
    /// <summary>Plays a network URL (never treated as a file path). The connection is made in the background by the engine.</summary>
    void PlayStream(string url);
    event Action<float>? BufferingChanged;   // cache fill 0..100 (LibVLC thread)
    event Action? PausedChanged;             // the engine paused (LibVLC thread)
    void TogglePause();
    void NextFrame();
    void Stop();
    bool AddSubtitle(string path);
    bool Snapshot(string path);
    string ToggleSubtitles();

    // --- Phase 2D: audio and subtitle control ---
    event Action? MediaStarted;       // raised when playback of a new media begins (LibVLC thread)
    event Action? TracksChanged;      // audio/subtitle track list or selection changed (LibVLC thread)
    event Action? DevicesChanged;     // an audio output device change was reported (LibVLC thread)
    IReadOnlyList<TrackInfo> AudioTracks { get; }
    int AudioTrack { get; }
    bool SetAudioTrack(int id);
    IReadOnlyList<TrackInfo> SubtitleTracks { get; }
    int SubtitleTrack { get; }
    bool SetSubtitleTrack(int id);
    long AudioDelayMs { get; set; }
    long SubtitleDelayMs { get; set; }
    IReadOnlyList<float> EqBandFrequencies { get; }
    IReadOnlyList<string> EqPresets { get; }
    EqSettings? EqPreset(int index);
    bool ApplyEqualizer(EqSettings? eq);   // null or Enabled=false removes the equalizer
    // --- Phase 7N: channel mode and speaker routing ---
    /// <summary>The mode the audio output reports; Original when nothing is forced or no audio is open.</summary>
    ChannelMode ChannelMode { get; }
    /// <summary>Forces a mode on the current audio output. Original cannot be set: it returns with the next media.</summary>
    bool SetChannelMode(ChannelMode mode);
    bool RoutingAvailable { get; }
    /// <summary>The routing options LibVLC was started with ("" = original routing).</summary>
    string ActiveRouting { get; }
    IReadOnlyList<AudioDeviceInfo> AudioDevices { get; }
    string? CurrentAudioDevice { get; }
    bool SetAudioDevice(string id);
    SubtitleStyle SubtitleStyle { get; set; }   // used the next time media is opened
    bool ReopenWithSubtitleStyle();             // re-opens the current media at the same position so the style takes effect
}
