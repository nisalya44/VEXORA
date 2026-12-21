namespace Vexora.Core;

public enum StreamState { None, Connecting, Buffering, Playing, Paused, Ended, Failed, Stopped }

public enum StreamEnd { Finished, Dropped, NeverStarted }

/// <summary>
/// The state of the network stream that is loaded, driven only by real engine events (and a connect timeout, because LibVLC
/// can sit on a silent server or an unanswered sign-in forever). It never retries anything.
/// </summary>
public sealed class StreamTracker
{
    public const long ConnectTimeoutMs = 30_000;
    /// <summary>A finite stream that ends further than this from its reported length was cut off.</summary>
    public const long EarlyEndMs = 5_000;

    private long _since, _lastTime, _length;
    private bool _playing;

    public StreamState State { get; private set; }
    public int BufferPercent { get; private set; }
    public bool Active => State is StreamState.Connecting or StreamState.Buffering or StreamState.Playing or StreamState.Paused;

    public void Start(long nowMs) { State = StreamState.Connecting; _since = nowMs; _lastTime = 0; _length = 0; _playing = false; BufferPercent = 0; }
    public void Reset() { State = StreamState.None; _playing = false; }
    public void Stop() { if (State != StreamState.None) State = StreamState.Stopped; }

    public void OnPlaying() { if (Active) { State = StreamState.Playing; _playing = true; } }
    public void OnPaused() { if (Active) State = StreamState.Paused; }

    public void OnBuffering(float percent)
    {
        BufferPercent = (int)Math.Clamp(percent, 0, 100);
        if (!_playing || !Active || State == StreamState.Paused) return;     // before Playing this is still "Connecting"
        State = BufferPercent < 100 ? StreamState.Buffering : StreamState.Playing;
    }

    /// <summary>Remember how far playback really got, to judge an end later.</summary>
    public void Progress(long timeMs, long lengthMs) { if (timeMs > 0) _lastTime = timeMs; if (lengthMs > 0) _length = lengthMs; }

    public void OnFailed() { if (State != StreamState.None && State != StreamState.Stopped) State = StreamState.Failed; }

    public StreamEnd OnEnded()
    {
        if (_lastTime <= 0) { State = StreamState.Failed; return StreamEnd.NeverStarted; }
        State = StreamState.Ended;
        return _length > 0 && _lastTime < _length - EarlyEndMs ? StreamEnd.Dropped : StreamEnd.Finished;
    }

    /// <summary>True once, when the connection has taken too long. The caller then stops the player.</summary>
    public bool CheckTimeout(long nowMs)
    {
        if (State != StreamState.Connecting || nowMs - _since < ConnectTimeoutMs) return false;
        State = StreamState.Failed;
        return true;
    }

    /// <summary>Seeking needs a known length and an engine that says it can: LibVLC reports "seekable" even while still connecting.</summary>
    public static bool CanSeek(long lengthMs, bool engineSeekable) => lengthMs > 0 && engineSeekable;
}
