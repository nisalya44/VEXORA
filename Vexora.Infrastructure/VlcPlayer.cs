using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

public sealed class VlcPlayer : IPlayer
{
    private readonly LibVLC _vlc;
    public MediaPlayer Native { get; }
    public event Action? Ended;
    public event Action? Failed;
    private int _lastSpu = -1;

    public VlcPlayer()
    {
        LibVLCSharp.Shared.Core.Initialize();
        _vlc = new LibVLC();
        Native = new MediaPlayer(_vlc) { EnableKeyInput = false, EnableMouseInput = false };
        Native.EndReached += (_, _) => Ended?.Invoke();
        Native.EncounteredError += (_, _) => Failed?.Invoke();
    }

    public bool IsPlaying => Native.IsPlaying;
    public long Time => Math.Max(0, Native.Time);
    public long Length => Math.Max(0, Native.Length);
    public float Position { get => Math.Max(0, Native.Position); set { if (Native.IsSeekable) Native.Position = value; } }
    public int Volume { get => Native.Volume; set => Native.Volume = value; }
    public bool Mute { get => Native.Mute; set => Native.Mute = value; }
    public float Rate { set => Native.SetRate(value); }

    public void Play(string path)
    {
        using var media = new Media(_vlc, path, FromType.FromPath);
        Native.Play(media);
    }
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
    public void Dispose() { Ended = null; Failed = null; Native.Stop(); Native.Dispose(); _vlc.Dispose(); }
}
