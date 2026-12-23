namespace Vexora.Core;

public enum VisualizerStyle { Bars = 0, Circular = 1, Waveform = 2 }

public enum VisualizerPalette { Theme = 0, Aurora = 1, Sunset = 2, Emerald = 3, Fire = 4, Ice = 5 }

public static class VisualizerColors
{
    /// <summary>Colour stops from bass/left to treble/right. Empty for <see cref="VisualizerPalette.Theme"/>, which follows the app accent.</summary>
    public static string[] Stops(VisualizerPalette palette) => palette switch
    {
        VisualizerPalette.Aurora => new[] { "#A8FFF4", "#6A8CFF", "#8A4DFF", "#E05CF0", "#8FD0FF" },
        VisualizerPalette.Sunset => new[] { "#8FA8C8", "#E0608C", "#FFC04D", "#E8577A", "#B8D4F0" },
        VisualizerPalette.Emerald => new[] { "#B6FF6A", "#2EE6A0", "#14C8C8", "#3A8CFF" },
        VisualizerPalette.Fire => new[] { "#FFE45C", "#FF9A2E", "#FF4D3D", "#D1206E" },
        VisualizerPalette.Ice => new[] { "#FFFFFF", "#A8E8FF", "#4DB8FF", "#3D6BFF" },
        _ => Array.Empty<string>(),
    };
}

public static class AudioMedia
{
    /// <summary>Containers that are audio even when they carry cover art that looks like a video track.</summary>
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".opus", ".wma", ".aif", ".aiff", ".ape", ".alac" };

    public static bool HasAudioExtension(string path) => AudioExtensions.Contains(Path.GetExtension(path));

    /// <summary>For other containers (.ogg, .mp4, .webm ...) the engine's track counts decide, once it has had time to find them.</summary>
    public static bool IsAudioOnly(string path, int videoTracks, int audioTracks, long timeMs) =>
        HasAudioExtension(path) || (timeMs >= 800 && videoTracks <= 0 && audioTracks > 0);
}

public static class PlaylistOrder
{
    /// <summary>Next usable index after <paramref name="current"/> (-1 = from the top), or -1 at the end. Never loops forever.</summary>
    public static int Next(int count, int current, bool repeatAll, Func<int, bool> usable)
    {
        for (int step = 1; step <= count; step++)
        {
            int i = current + step;
            if (i >= count) { if (!repeatAll) return -1; i %= count; }
            if (usable(i)) return i;
        }
        return -1;
    }
}

/// <summary>
/// Mono 16-bit samples indexed by the time they are meant to be heard (LibVLC clock, microseconds). The decoder delivers
/// audio slightly ahead of time, so the reader asks for the window that ends "now". No allocation after construction.
/// </summary>
public sealed class PcmTimeline
{
    private readonly short[] _ring;
    private readonly object _gate = new();
    private long _written, _endPts;
    public int Rate { get; }

    public PcmTimeline(int rate, int seconds = 6) { Rate = rate; _ring = new short[rate * seconds]; }

    public void Write(ReadOnlySpan<short> samples, long pts)
    {
        lock (_gate)
        {
            int total = samples.Length;
            if (total > _ring.Length) samples = samples[^_ring.Length..];
            int at = (int)((_written + total - samples.Length) % _ring.Length);
            int first = Math.Min(samples.Length, _ring.Length - at);
            samples[..first].CopyTo(_ring.AsSpan(at));
            samples[first..].CopyTo(_ring);
            _written += total;
            _endPts = pts + total * 1_000_000L / Rate;
        }
    }

    public void Clear() { lock (_gate) { _written = 0; _endPts = 0; } }

    /// <summary>Fills <paramref name="window"/> with the samples ending at <paramref name="now"/>. False when that moment is not buffered.</summary>
    public bool Read(long now, Span<float> window)
    {
        lock (_gate)
        {
            long end = _written - Math.Max(0, (_endPts - now) * Rate / 1_000_000);
            long start = end - window.Length;
            if (start < 0 || start < _written - _ring.Length) return false;
            if (now - _endPts > 250_000) return false;                       // nothing recent: the source stalled or ended
            for (int i = 0; i < window.Length; i++) window[i] = _ring[(int)((start + i) % _ring.Length)] / 32768f;
            return true;
        }
    }
}

/// <summary>Turns a window of samples into log-spaced bands (bass to treble) with smoothing, peaks and a bass beat. Reuses its buffers.</summary>
public sealed class SpectrumAnalyzer
{
    public const int Size = 2048;
    private readonly float[] _re = new float[Size], _im = new float[Size], _hann = new float[Size];
    private readonly int[] _edges;
    private readonly float[] _peakHold;
    private float _bassAverage;

    public float[] Bands { get; }
    public float[] Peaks { get; }
    /// <summary>Jumps to 1 on a bass hit and fades out.</summary>
    public float Beat { get; private set; }

    /// <summary>Average level (0..1) of the low, middle and high thirds.</summary>
    public float Bass => Average(0);
    public float Mid => Average(1);
    public float Treble => Average(2);

    private float Average(int third)
    {
        int size = Bands.Length / 3; float sum = 0;
        for (int i = third * size; i < (third + 1) * size; i++) sum += Bands[i];
        return sum / Math.Max(1, size);
    }

    public SpectrumAnalyzer(int rate, int bands = 48)
    {
        Bands = new float[bands]; Peaks = new float[bands]; _peakHold = new float[bands]; _edges = new int[bands + 1];
        for (int i = 0; i < Size; i++) _hann[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (Size - 1));
        double low = 40, high = Math.Min(16000, rate / 2.0);
        for (int b = 0; b <= bands; b++)
        {
            int bin = (int)Math.Round(low * Math.Pow(high / low, b / (double)bands) * Size / rate);
            _edges[b] = b == 0 ? Math.Max(1, bin) : Math.Clamp(bin, _edges[b - 1] + 1, Size / 2);
        }
    }

    public void Reset() { Array.Clear(Bands); Array.Clear(Peaks); Array.Clear(_peakHold); _bassAverage = 0; Beat = 0; }

    /// <param name="samples">At least <see cref="Size"/> samples in -1..1; pass silence to let the bars fall.</param>
    /// <param name="dt">Seconds since the previous call.</param>
    public void Process(ReadOnlySpan<float> samples, float dt)
    {
        for (int i = 0; i < Size; i++) { _re[i] = samples[i] * _hann[i]; _im[i] = 0; }
        Fft(_re, _im);
        float fall = MathF.Exp(-dt * 9f), bass = 0;
        for (int b = 0; b < Bands.Length; b++)
        {
            float max = 0;
            for (int k = _edges[b]; k < Math.Max(_edges[b] + 1, _edges[b + 1]) && k < Size / 2; k++)
                max = Math.Max(max, _re[k] * _re[k] + _im[k] * _im[k]);
            float amplitude = MathF.Sqrt(max) * 4f / Size;                    // full-scale sine = 1
            float level = Math.Clamp((20f * MathF.Log10(amplitude + 1e-9f) + 60f) / 60f, 0, 1);
            Bands[b] = level > Bands[b] ? level : level + (Bands[b] - level) * fall;
            if (Bands[b] >= Peaks[b]) { Peaks[b] = Bands[b]; _peakHold[b] = 0.45f; }
            else if (_peakHold[b] > 0) _peakHold[b] -= dt;
            else Peaks[b] = Math.Max(Bands[b], Peaks[b] - dt * 0.7f);
            if (b < Bands.Length / 6) bass += level;
        }
        bass /= Math.Max(1, Bands.Length / 6);
        Beat = bass > 0.25f && bass > _bassAverage * 1.18f ? 1f : Math.Max(0, Beat - dt * 4f);
        _bassAverage += (bass - _bassAverage) * Math.Min(1, dt * 3f);
    }

    private static void Fft(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j |= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            float angle = -2 * MathF.PI / len, wr = MathF.Cos(angle), wi = MathF.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                float cr = 1, ci = 0;
                for (int k = i; k < i + len / 2; k++)
                {
                    int m = k + len / 2;
                    float tr = re[m] * cr - im[m] * ci, ti = re[m] * ci + im[m] * cr;
                    re[m] = re[k] - tr; im[m] = im[k] - ti; re[k] += tr; im[k] += ti;
                    (cr, ci) = (cr * wr - ci * wi, cr * wi + ci * wr);
                }
            }
        }
    }
}
