namespace Vexora.Core;

public record MediaItem(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

public interface IPlayer : IDisposable
{
    bool IsPlaying { get; }
    long Time { get; }
    long Length { get; }
    float Position { get; set; }
    int Volume { get; set; }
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
    void TogglePause();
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
    IReadOnlyList<AudioDeviceInfo> AudioDevices { get; }
    string? CurrentAudioDevice { get; }
    bool SetAudioDevice(string id);
    SubtitleStyle SubtitleStyle { get; set; }   // used the next time media is opened
    bool ReopenWithSubtitleStyle();             // re-opens the current media at the same position so the style takes effect
}
