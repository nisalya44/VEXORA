using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Phase 7D: a second, inaudible MediaPlayer that decodes the file being played only to feed the visualizer.
/// LibVLC's audio callbacks replace a player's output, so they are attached to this player and never to the audible one:
/// device, volume, equalizer and delay of the real playback are untouched. It follows the real player's position.
/// </summary>
public sealed class VlcAudioTap : IDisposable
{
    public const int SampleRate = 44100;
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _player;
    private readonly MediaPlayer.LibVLCAudioPlayCb _play;          // delegates are held so they are not collected while native code uses them
    private readonly MediaPlayer.LibVLCAudioFlushCb _flush;
    private short[] _scratch = new short[8192];
    private string? _path;
    private bool _paused, _disposed;
    private float _rate = 1;
    private long _lastSeek;

    public PcmTimeline Samples { get; } = new(SampleRate);
    public long Clock => _vlc.Clock;
    public string? Path => _path;

    public VlcAudioTap(LibVLC vlc)
    {
        _vlc = vlc;
        _player = new MediaPlayer(vlc) { EnableKeyInput = false, EnableMouseInput = false };
        _play = OnPlay;
        _flush = (_, _) => Samples.Clear();
        _player.SetAudioFormat("S16N", SampleRate, 1);
        _player.SetAudioCallbacks(_play, null, null, _flush, null);
    }

    private void OnPlay(IntPtr data, IntPtr samples, uint count, long pts)    // LibVLC audio thread: copy and leave
    {
        try
        {
            int n = (int)count;
            if (_scratch.Length < n) _scratch = new short[n * 2];
            Marshal.Copy(samples, _scratch, 0, n);
            Samples.Write(_scratch.AsSpan(0, n), pts);
        }
        catch { /* an exception must never cross back into native code */ }
    }

    /// <summary>Call a few times a second while audio is loaded. Starts, pauses and re-aligns the tap to the audible player.</summary>
    public void Follow(string path, long timeMs, bool paused, float rate, int audioTrack)
    {
        if (_disposed) return;
        if (_path != path)
        {
            Stop();
            using var media = new Media(_vlc, path, FromType.FromPath);
            media.AddOption(":no-video");
            media.AddOption(":no-spu");
            if (timeMs > 500) media.AddOption(FormattableString.Invariant($":start-time={timeMs / 1000.0:0.###}"));
            _path = path; _paused = false; _rate = 1;
            _lastSeek = Environment.TickCount64;
            _player.Play(media);
            return;
        }
        var state = _player.State;
        if (state is VLCState.Ended or VLCState.Stopped)                    // e.g. the user sought back after the tap reached the end
        {
            if (!paused && Environment.TickCount64 - _lastSeek > 1500 && _player.Length - timeMs > 1500) _path = null;
            return;
        }
        if (state is not (VLCState.Playing or VLCState.Paused)) return;
        if (audioTrack >= 0 && _player.AudioTrack != audioTrack) _player.SetAudioTrack(audioTrack);
        if (Math.Abs(rate - _rate) > 0.001f) { _player.SetRate(rate); _rate = rate; }
        if (paused != _paused) { _player.SetPause(paused); _paused = paused; }
        if (!paused && Environment.TickCount64 - _lastSeek > 1000 && Math.Abs(_player.Time - timeMs) > 450)
        {
            _lastSeek = Environment.TickCount64;
            Samples.Clear();
            _player.Time = timeMs;
        }
    }

    public void Stop()
    {
        if (_path == null) return;
        _path = null;
        _player.Stop();
        Samples.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        _player.Dispose();
    }
}
