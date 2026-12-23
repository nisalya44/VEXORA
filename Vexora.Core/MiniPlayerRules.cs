namespace Vexora.Core;

// Phase 7I: floating mini player. Pure geometry and minimize rules, so they can be tested without a window.

public readonly record struct PixelRect(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
}

public static class MiniPlayerRules
{
    public const double DefaultWidth = 420, DefaultHeight = 260, MinWidth = 320, MinHeight = 220;
    public const int DefaultHideSeconds = 3, MaxHideSeconds = 30;
    private const double MinRatio = 0.5, MaxRatio = 2.5;      // outside this the video is letterboxed instead

    public static int CleanHideSeconds(int seconds) => seconds <= 0 ? DefaultHideSeconds : Math.Min(seconds, MaxHideSeconds);

    /// <summary>Shrinks and moves a window so all of it is on the given work area (a monitor may be gone or smaller).</summary>
    public static PixelRect Fit(PixelRect window, PixelRect work)
    {
        double w = Math.Min(window.Width, work.Width), h = Math.Min(window.Height, work.Height);
        double x = Math.Clamp(window.Left, work.Left, work.Right - w), y = Math.Clamp(window.Top, work.Top, work.Bottom - h);
        return new(x, y, x + w, y + h);
    }

    /// <summary>
    /// Keeps the video area at <paramref name="ratio"/> while the window is resized. <paramref name="edge"/> is the Win32 WMSZ value
    /// (1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right); the opposite side stays put.
    /// </summary>
    public static PixelRect KeepAspect(PixelRect r, int edge, double ratio, double chromeW, double chromeH, double minW, double minH)
    {
        if (!(ratio > 0) || !double.IsFinite(ratio)) return r;
        ratio = Math.Clamp(ratio, MinRatio, MaxRatio);
        double vw = edge is 3 or 6 ? (r.Height - chromeH) * ratio : r.Width - chromeW;
        vw = Math.Max(vw, Math.Max(minW - chromeW, (minH - chromeH) * ratio));
        double w = vw + chromeW, h = vw / ratio + chromeH;
        bool fromLeft = edge is 1 or 4 or 7, fromTop = edge is 3 or 4 or 5;
        double left = fromLeft ? r.Right - w : r.Left, top = fromTop ? r.Bottom - h : r.Top;
        return new(left, top, left + w, top + h);
    }
}

public enum MinimizeAction { None, Pause, Resume }

/// <summary>Pause When Minimized: applies only when no playback window is left on screen, and only undoes its own pause.</summary>
public sealed class MinimizePause
{
    private bool _paused;

    public MinimizeAction Update(bool mainMinimized, bool miniShown, bool miniMinimized, bool playing, bool enabled)
    {
        if (mainMinimized && (!miniShown || miniMinimized))
        {
            if (_paused || !enabled || !playing) return MinimizeAction.None;
            _paused = true;
            return MinimizeAction.Pause;
        }
        if (!_paused) return MinimizeAction.None;
        _paused = false;
        return playing ? MinimizeAction.None : MinimizeAction.Resume;
    }
}
