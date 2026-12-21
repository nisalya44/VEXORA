using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>A second MediaPlayer on the shared LibVLC instance. The playback player is never touched.</summary>
public sealed class VlcRecordingEngine : IRecordingEngine
{
    private readonly LibVLC _vlc;
    private MediaPlayer? _player;
    private Media? _media;
    private volatile bool _failed;
    public bool Failed => _failed;

    internal VlcRecordingEngine(LibVLC vlc) => _vlc = vlc;   // does not own the instance

    public bool Start(string url, string path)
    {
        Stop();
        _failed = false;
        _media = new Media(_vlc, new Uri(MediaSource.EngineLocation(url)));
        _media.AddOption(RecordingOutput.Sout(path));
        _media.AddOption(":sout-all");
        _media.AddOption(":sout-keep");
        _player = new MediaPlayer(_vlc);
        _player.EncounteredError += (_, _) => _failed = true;  // flag only: no Stop() inside callbacks
        _player.EndReached += (_, _) => _failed = true;
        return _player.Play(_media);
    }

    public void Stop()
    {
        _player?.Stop(); _player?.Dispose(); _player = null;
        _media?.Dispose(); _media = null;
    }

    public void Dispose() => Stop();
}
