using System.Globalization;
namespace Vexora.Core;

/// <summary>The range the user asked for, in seconds from the start of the file.</summary>
public sealed record ClipRange(double Start, double End);

/// <summary>A video keyframe, in seconds from the start of the file.</summary>
public sealed record Keyframe(double Pts, double Dts);

/// <summary>What FFmpeg is told (seek and length) and where the copy is expected to really begin.</summary>
public sealed record ClipPlan(double Seek, double Length, double ActualStart)
{
    /// <summary>Drop packets from before the seek point. MPEG-TS sources only, where the keyframe comes after it.</summary>
    public bool DropPreRoll { get; init; }
    /// <summary>Frame-accurate transport stream clips: decoded time to discard after the seek.</summary>
    public double Trim { get; init; }
}

public static class ClipRules
{
    public const double MinSeconds = 0.5;

    public static IReadOnlyList<ConversionPreset> Containers(IEnumerable<ConversionPreset> available) =>
        available.Where(p => !RemuxRules.IsSubtitleFile(p)).ToList();

    /// <summary>Cover art is left out: copying it into a clip corrupts the clip's timestamps.</summary>
    public static IReadOnlyList<MediaStreamInfo> Recommended(ConversionPreset p, SourceProbe source) =>
        RemuxRules.Recommended(p, source).Where(s => !s.IsAttachedPicture).ToList();

    /// <summary>"HH:MM:SS.fff", "MM:SS" or plain seconds.</summary>
    public static bool TryParse(string? text, out double seconds)
    {
        seconds = 0;
        var parts = (text ?? "").Trim().Split(':');
        if (parts.Length > 3) return false;
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            if (!double.TryParse(parts[i], last ? NumberStyles.AllowDecimalPoint : NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return false;
            if (i > 0 && v >= 60) return false;
            seconds = seconds * 60 + v;
        }
        return double.IsFinite(seconds);
    }

    public static string Format(double seconds) =>
        TimeSpan.FromMilliseconds(Math.Round(Math.Max(0, seconds) * 1000)) is var t
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}") : "";

    public static string? Validate(ClipRange c, double? duration)
    {
        if (!double.IsFinite(c.Start) || !double.IsFinite(c.End) || c.Start < 0) return "Enter a valid start and end time.";
        if (c.End - c.Start < MinSeconds) return "The end must be at least half a second after the start.";
        if (duration is not > 0) return "The source does not state its duration, so it cannot be trimmed safely.";
        if (c.End > duration.Value + 0.05) return $"The end is past the end of the file ({Format(duration.Value)}).";
        return null;
    }

    /// <summary>
    /// Stream copy can only begin video on a keyframe, so seek to the keyframe itself. That keeps sound, subtitles and
    /// chapters lined up with the picture. FFmpeg aims about 0.13 s early in files with B-frames, hence the 0.2 s nudge;
    /// MPEG-TS has to be approached from just before the keyframe.
    /// </summary>
    public static ClipPlan Plan(ClipRange c, Keyframe? key, bool transportStream)
    {
        if (key == null) return new(c.Start, c.End - c.Start, c.Start);      // no video
        double seek = Math.Max(0, transportStream ? key.Dts - 0.05 : key.Pts <= 0.05 ? 0 : key.Pts + 0.2);
        return new(seek, c.End - seek, Math.Max(0, key.Pts)) { DropPreRoll = transportStream && seek > 0 };
    }
}
