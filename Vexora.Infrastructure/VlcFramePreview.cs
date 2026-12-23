using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
namespace Vexora.Infrastructure;

/// <summary>
/// Small preview frames for the timeline: a second, silent MediaPlayer that draws into memory instead of a window.
/// The playing video is never touched. Call Request as the pointer moves, then Tick and TryTakeFrame a few times a second.
/// </summary>
public sealed class VlcFramePreview : IDisposable
{
    public const int MaxWidth = 200, MaxHeight = 140;
    private const int SeekEveryMs = 150, SettleMs = 450, SameSpotMs = 500;

    private readonly LibVLC _vlc;
    private readonly MediaPlayer _player;
    // Delegates are held so they are not collected while native code uses them.
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
    private readonly object _gate = new();
    private IntPtr _buffer;
    private int _width, _height;
    private byte[]? _frame;
    private bool _fresh, _disposed;
    private string? _path;
    private long _wanted = -1, _shown = -1, _seekedAt;
    private int _framesSinceSeek;

    public VlcFramePreview(LibVLC vlc)
    {
        _vlc = vlc;
        _player = new MediaPlayer(vlc) { EnableKeyInput = false, EnableMouseInput = false };
        _format = OnFormat; _cleanup = OnCleanup; _lock = OnLock; _display = OnDisplay;
        _player.SetVideoFormatCallbacks(_format, _cleanup);
        _player.SetVideoCallbacks(_lock, null, _display);
    }

    public string? Path => _path;

    /// <summary>The preview size for a source picture: fits the box and keeps the shape.</summary>
    public static (int Width, int Height) Fit(long width, long height)
    {
        if (width <= 0 || height <= 0) return (MaxWidth, 112);
        double k = Math.Min(MaxWidth / (double)width, MaxHeight / (double)height);
        return (Math.Max(16, (int)(width * k) / 8 * 8), Math.Max(16, (int)(height * k) / 2 * 2));
    }

    public void Request(string path, long timeMs)
    {
        if (_disposed) return;
        if (_path != path)
        {
            Stop();
            _path = path;
            Open();
        }
        _wanted = Math.Max(0, timeMs);
    }

    private void Open()
    {
        using var media = new Media(_vlc, _path!, FromType.FromPath);
        foreach (var option in new[] { ":no-audio", ":no-spu", ":input-fast-seek", ":avcodec-hw=none" }) media.AddOption(option);
        _shown = -1; _seekedAt = Environment.TickCount64; _framesSinceSeek = 0;
        _player.Play(media);
    }

    public void Tick()
    {
        if (_disposed || _path == null || _wanted < 0) return;
        var state = _player.State;
        if (state is VLCState.Ended or VLCState.Stopped)
        {
            if (Math.Abs(_wanted - _shown) > SameSpotMs && Environment.TickCount64 - _seekedAt > 1000) { _player.Stop(); Open(); }
            return;
        }
        if (state is not (VLCState.Playing or VLCState.Paused)) return;
        long now = Environment.TickCount64;
        if (Math.Abs(_wanted - _shown) > SameSpotMs && now - _seekedAt >= SeekEveryMs)
        {
            var length = _player.Length;
            _shown = _wanted; _seekedAt = now; _framesSinceSeek = 0;
            _player.SetPause(false);
            _player.Time = length > 2000 ? Math.Min(_wanted, length - 1500) : _wanted;
        }
        // One picture is enough: pause so an idle pointer costs no CPU.
        else if (state == VLCState.Playing && _framesSinceSeek > 0 && now - _seekedAt > SettleMs) _player.SetPause(true);
    }

    /// <summary>The newest picture as BGRA rows (width * 4 bytes each), once.</summary>
    public bool TryTakeFrame(out byte[] pixels, out int width, out int height)
    {
        lock (_gate)
        {
            pixels = _frame ?? Array.Empty<byte>(); width = _width; height = _height;
            if (!_fresh || _frame == null) return false;
            pixels = (byte[])_frame.Clone();
            _fresh = false;
            return true;
        }
    }

    public void Stop()
    {
        if (_path == null) return;
        _path = null; _wanted = _shown = -1;
        _player.Stop();                                         // the callbacks never wait on the UI thread, so this cannot deadlock
        lock (_gate) { _fresh = false; }
    }

    // ---- LibVLC video thread ----
    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        try
        {
            var (w, h) = Fit(width, height);
            lock (_gate)
            {
                Free();
                _width = w; _height = h;
                _buffer = Marshal.AllocHGlobal(w * 4 * (h + 32));
                _frame = new byte[w * 4 * h];
                _fresh = false;
            }
            Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
            width = (uint)w; height = (uint)h; pitches = (uint)(w * 4); lines = (uint)h;
            return 1;
        }
        catch { return 0; }                                     // an exception must never cross back into native code
    }

    private void OnCleanup(ref IntPtr opaque) { }               // the buffer is reused or freed on Dispose

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, _buffer);
        return IntPtr.Zero;
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        lock (_gate)
        {
            if (_buffer == IntPtr.Zero || _frame == null) return;
            Marshal.Copy(_buffer, _frame, 0, _frame.Length);
            _fresh = true;
            _framesSinceSeek++;
        }
    }

    private void Free() { if (_buffer != IntPtr.Zero) { Marshal.FreeHGlobal(_buffer); _buffer = IntPtr.Zero; } }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        _player.Dispose();
        lock (_gate) Free();
    }
}
