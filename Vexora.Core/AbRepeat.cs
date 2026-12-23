namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 7H: A-B repeat. Session-only state and timing rules; nothing here is ever saved.
// ---------------------------------------------------------------------------------------------

public enum AbResult { ASet, BSet, NeedsA, BeforeA, TooShort }

public sealed class AbRepeat
{
    public const long MinLengthMs = 1000;          // shorter ranges stutter instead of looping
    public const long EndMarginMs = 1000;          // B stays clear of the end, so the engine never reports "ended" first
    public const long SeekToleranceMs = 500;       // a manual seek this close to the range still counts as inside
    private const long MaxEstimateMs = 500, MinSeekGapMs = 250, RetryMs = 1500, LandedMarginMs = 200;

    public long? A { get; private set; }
    public long? B { get; private set; }
    public bool Active => A != null && B != null;

    private long _lastTime = -1, _lastTimeAt, _seekAt;
    private bool _seeking;

    public AbResult SetA(long time, long length)
    {
        long a = Clamp(time, length);
        if (B is long b)
        {
            if (a >= b) return AbResult.BeforeA;
            if (b - a < MinLengthMs) return AbResult.TooShort;
        }
        else if (length > 0 && length - EndMarginMs - a < MinLengthMs) return AbResult.TooShort;
        A = a; ResetTiming();
        return AbResult.ASet;
    }

    public AbResult SetB(long time, long length)
    {
        if (A is not long a) return AbResult.NeedsA;
        long b = Clamp(time, length);
        if (b <= a) return AbResult.BeforeA;
        if (b - a < MinLengthMs) return AbResult.TooShort;
        B = b; ResetTiming();
        return AbResult.BSet;
    }

    /// <summary>Removes both points. Returns false when there was nothing to remove.</summary>
    public bool Clear()
    {
        bool had = A != null || B != null;
        A = B = null; ResetTiming();
        return had;
    }

    /// <summary>A manual seek. Outside a complete loop it clears it; with only A set the user is free to look for B.</summary>
    public bool OnUserSeek(long target)
    {
        ResetTiming();
        if (A is not long a || B is not long b) return false;
        return (target < a - SeekToleranceMs || target > b + SeekToleranceMs) && Clear();
    }

    /// <summary>
    /// Called about 15 times a second. True means "seek to A now". The engine only reports its time a few times a second, so the
    /// position between reports is estimated from the speed. One seek is issued per pass, and repeated only if it never lands.
    /// </summary>
    public bool Tick(long time, double rate, bool playing, long now)
    {
        if (A == null || B is not long b) return false;
        if (time != _lastTime || !playing) { _lastTime = time; _lastTimeAt = now; }
        if (_seeking)
        {
            long since = now - _seekAt;
            if (since < MinSeekGapMs) return false;
            if (time < b - LandedMarginMs) _seeking = false;
            else if (since < RetryMs) return false;
            else _seeking = false;
        }
        if (!playing) return false;
        long estimate = time + Math.Min(MaxEstimateMs, (long)((now - _lastTimeAt) * Math.Max(0, rate)));
        if (estimate < b) return false;
        _seeking = true; _seekAt = now; _lastTime = -1;
        return true;
    }

    private static long Clamp(long time, long length) =>
        Math.Clamp(time, 0, length > 0 ? Math.Max(0, length - EndMarginMs) : long.MaxValue);

    private void ResetTiming() { _seeking = false; _lastTime = -1; }
}
