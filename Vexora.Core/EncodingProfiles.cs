using System.Globalization;
namespace Vexora.Core;

public enum VideoCodec { H264, H265, Av1 }
public enum RateControl { Quality, Bitrate }
public enum EncodeSpeed { Fastest, Fast, Medium, Slow, Slower }
public enum VideoResolution { Original, P2160, P1440, P1080, P720, P480, Custom }
public enum HardwarePolicy { SoftwareOnly, PreferHardware, RequireHardware }

/// <summary>Strictly typed settings. There is deliberately no free-text FFmpeg argument.</summary>
public sealed record EncodingSettings
{
    public VideoCodec Codec { get; init; }
    public RateControl Rate { get; init; }
    /// <summary>CRF-style value: lower is better. 1-51 for H.264/H.265, 1-63 for AV1.</summary>
    public int Quality { get; init; } = 21;
    public double VideoMbps { get; init; } = 8;
    public VideoResolution Resolution { get; init; }
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    /// <summary>When false, a source smaller than the chosen resolution keeps its own size.</summary>
    public bool AllowUpscale { get; init; } = true;
    /// <summary>0 keeps the source frame rate.</summary>
    public int Fps { get; init; }
    public EncodeSpeed Speed { get; init; } = EncodeSpeed.Medium;
    public int AudioKbps { get; init; } = 192;
    public HardwarePolicy Hardware { get; init; }
}

/// <summary>What a job remembers: a copy of the settings, so later profile edits cannot change it.</summary>
public sealed record EncodingSelection(string ProfileId, string Name, EncodingSettings Settings);

public sealed record EncodingProfile(string Id, string Name, string Description, EncodingSettings Settings, bool BuiltIn = false)
{
    public override string ToString() => BuiltIn ? Name : Name + " (custom)";
}

public static class EncodingRules
{
    public static readonly IReadOnlyList<int> FrameRates = new[] { 0, 24, 25, 30, 50, 60 };
    public static readonly IReadOnlyList<int> AudioRates = new[] { 64, 96, 128, 160, 192, 256, 320 };

    public static int MaxQuality(VideoCodec c) => c == VideoCodec.Av1 ? 63 : 51;

    public static string? Validate(EncodingSettings? s)
    {
        if (s == null) return "Encoding settings are missing.";
        if (!Enum.IsDefined(s.Codec) || !Enum.IsDefined(s.Rate) || !Enum.IsDefined(s.Speed)
            || !Enum.IsDefined(s.Resolution) || !Enum.IsDefined(s.Hardware)) return "An encoding option is not recognised.";
        if (s.Rate == RateControl.Quality && (s.Quality < 1 || s.Quality > MaxQuality(s.Codec)))
            return $"Quality must be between 1 and {MaxQuality(s.Codec)}.";
        if (s.Rate == RateControl.Bitrate && !(s.VideoMbps >= 0.1 && s.VideoMbps <= 200)) return "Video bitrate must be 0.1 to 200 Mbps.";
        if (s.Resolution == VideoResolution.Custom && (s.Width is < 64 or > 7680 || s.Height is < 64 or > 4320 || s.Width % 2 != 0 || s.Height % 2 != 0))
            return "Custom size must use even numbers, from 64x64 to 7680x4320.";
        if (!FrameRates.Contains(s.Fps)) return "That frame rate is not supported.";
        if (!AudioRates.Contains(s.AudioKbps)) return "That audio bitrate is not supported.";
        return null;
    }

    /// <summary>Video settings apply only to real video conversions, never to copy or audio-to-MP4.</summary>
    public static bool VideoApplies(ConversionPreset p) => p.Video && !p.IsCopy && !p.FromAudio && p.Extension is ".mp4" or ".mkv";
    public static bool AudioBitrateApplies(ConversionPreset p) => !p.IsCopy && p.Args.Contains("-b:a");
    public static bool Applies(ConversionPreset p) => VideoApplies(p) || AudioBitrateApplies(p);

    public static string Summary(EncodingSettings s, ConversionPreset p)
    {
        var parts = new List<string>();
        if (VideoApplies(p))
        {
            parts.Add(s.Codec switch { VideoCodec.H264 => "H.264", VideoCodec.H265 => "H.265", _ => "AV1" });
            parts.Add(s.Rate == RateControl.Quality ? $"quality {s.Quality}" : string.Create(CultureInfo.InvariantCulture, $"{s.VideoMbps:0.##} Mbps"));
            parts.Add(s.Resolution switch { VideoResolution.Original => "original size", VideoResolution.Custom => $"fit {s.Width}x{s.Height}", _ => s.Resolution.ToString()[1..] + "p" });
            parts.Add(s.Fps == 0 ? "source FPS" : s.Fps + " FPS");
            parts.Add(s.Speed.ToString().ToLowerInvariant() + " speed");
            parts.Add(s.Hardware switch { HardwarePolicy.SoftwareOnly => "software", HardwarePolicy.PreferHardware => "hardware preferred", _ => "hardware required" });
        }
        if (AudioBitrateApplies(p)) parts.Add($"audio {s.AudioKbps} kbps");
        return parts.Count == 0 ? "No encoding settings apply to this format." : string.Join("  •  ", parts);
    }
}

public static class Encoders
{
    public static readonly IReadOnlyList<string> Hardware = new[]
    {
        "h264_nvenc", "h264_qsv", "h264_amf", "hevc_nvenc", "hevc_qsv", "hevc_amf", "av1_nvenc", "av1_qsv", "av1_amf",
    };

    private static string[] Software(VideoCodec c) => c switch
    {
        VideoCodec.H264 => new[] { "libx264" },
        VideoCodec.H265 => new[] { "libx265" },
        _ => new[] { "libsvtav1", "libaom-av1" },
    };

    /// <summary>Encoders to try, in order. Hardware ones must have passed an initialisation test.</summary>
    public static IReadOnlyList<string> Candidates(EncodingSettings s, EngineCapabilities c)
    {
        var prefix = s.Codec switch { VideoCodec.H264 => "h264_", VideoCodec.H265 => "hevc_", _ => "av1_" };
        var list = new List<string>();
        if (s.Hardware != HardwarePolicy.SoftwareOnly) list.AddRange(Hardware.Where(e => e.StartsWith(prefix) && c.Hardware.Contains(e)));
        if (s.Hardware != HardwarePolicy.RequireHardware && Software(s.Codec).FirstOrDefault(c.Encoders.Contains) is { } sw) list.Add(sw);
        return list;
    }

    public static string? WhyUnavailable(ConversionPreset p, EncodingSettings s, EngineCapabilities c)
    {
        if (!c.Muxers.Contains(p.Muxer)) return $"The installed FFmpeg cannot write {p.Extension} files.";
        var fixedEncoders = EncodingRules.VideoApplies(p) ? new[] { "aac" } : p.Encoders;
        if (!fixedEncoders.All(c.Encoders.Contains)) return "The installed FFmpeg is missing an encoder this format needs.";
        if (EncodingRules.VideoApplies(p) && Candidates(s, c).Count == 0)
            return s.Hardware == HardwarePolicy.RequireHardware
                ? "No working hardware encoder for this codec. Check the GPU driver, or choose 'Prefer hardware' or 'Software only'."
                : "The installed FFmpeg has no encoder for this codec.";
        return null;
    }
}

/// <summary>Turns validated settings into the arguments of an existing preset. Mapping stays in the engine.</summary>
public static class EncodingArguments
{
    public static ConversionPreset Apply(ConversionPreset p, EncodingSettings s, string? encoder)
    {
        if (EncodingRules.Validate(s) is { } problem) throw new ArgumentException(problem);
        if (EncodingRules.VideoApplies(p))
        {
            if (encoder == null) throw new ArgumentException("No video encoder was chosen.");
            var a = new List<string>(Video(s, encoder));
            a.AddRange(new[] { "-c:a", "aac", "-b:a", s.AudioKbps + "k" });
            if (p.Muxer == "mp4")
            {
                if (s.Codec == VideoCodec.H265) a.AddRange(new[] { "-tag:v", "hvc1" });
                a.AddRange(new[] { "-movflags", "+faststart" });
            }
            return p with { Args = a, Encoders = new[] { encoder, "aac" } };
        }
        if (!EncodingRules.AudioBitrateApplies(p)) return p;
        var args = p.Args.ToList();
        args[args.IndexOf("-b:a") + 1] = s.AudioKbps + "k";
        return p with { Args = args };
    }

    /// <summary>The video codec, quality and filter arguments for one encoder.</summary>
    public static IReadOnlyList<string> Video(EncodingSettings s, string encoder)
    {
        static string N(int v) => v.ToString(CultureInfo.InvariantCulture);
        int speed = (int)s.Speed;
        var a = new List<string> { "-c:v", encoder };
        bool x26x = encoder is "libx264" or "libx265", nvenc = encoder.EndsWith("_nvenc"), qsv = encoder.EndsWith("_qsv"), amf = encoder.EndsWith("_amf");

        if (x26x) a.AddRange(new[] { "-preset", new[] { "ultrafast", "fast", "medium", "slow", "slower" }[speed] });
        else if (encoder == "libsvtav1") a.AddRange(new[] { "-preset", new[] { "12", "10", "8", "5", "3" }[speed] });
        else if (encoder == "libaom-av1") a.AddRange(new[] { "-cpu-used", new[] { "8", "6", "4", "2", "1" }[speed], "-row-mt", "1" });
        else if (nvenc) a.AddRange(new[] { "-preset", new[] { "p1", "p3", "p4", "p6", "p7" }[speed] });
        else if (qsv) a.AddRange(new[] { "-preset", new[] { "veryfast", "fast", "medium", "slow", "veryslow" }[speed] });
        else if (amf) a.AddRange(new[] { "-quality", new[] { "speed", "speed", "balanced", "quality", "quality" }[speed] });
        else throw new ArgumentException("Unsupported encoder.");

        if (s.Rate == RateControl.Bitrate)
        {
            long k = (long)Math.Round(s.VideoMbps * 1000);
            a.AddRange(new[] { "-b:v", k + "k" });
            if (x26x || nvenc) a.AddRange(new[] { "-maxrate", k * 3 / 2 + "k", "-bufsize", k * 2 + "k" });
        }
        else if (nvenc) a.AddRange(new[] { "-rc", "vbr", "-cq", N(Math.Min(s.Quality, 51)), "-b:v", "0" });
        else if (qsv) a.AddRange(new[] { "-global_quality", N(Math.Min(s.Quality, 51)) });
        else if (amf)
        {
            // AMD's AV1 encoder uses a 0-255 scale.
            var qp = N(encoder == "av1_amf" ? Math.Min(s.Quality * 4, 255) : Math.Min(s.Quality, 51));
            a.AddRange(new[] { "-rc", "cqp", "-qp_i", qp, "-qp_p", qp });
        }
        else
        {
            a.AddRange(new[] { "-crf", N(s.Quality) });
            if (encoder == "libaom-av1") a.AddRange(new[] { "-b:v", "0" });
        }

        var filters = new List<string>();
        int height = s.Resolution switch { VideoResolution.P2160 => 2160, VideoResolution.P1440 => 1440, VideoResolution.P1080 => 1080, VideoResolution.P720 => 720, VideoResolution.P480 => 480, _ => 0 };
        filters.Add(height > 0 ? s.AllowUpscale ? $"scale=-2:{height}:flags=lanczos" : $"scale=-2:'trunc(min({height},ih)/2)*2'"
            : s.Resolution == VideoResolution.Custom ? $"scale=w={s.Width}:h={s.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2"
            : "scale=trunc(iw/2)*2:trunc(ih/2)*2");
        if (s.Fps > 0) filters.Add("fps=" + N(s.Fps));
        a.AddRange(new[] { "-vf", string.Join(",", filters), "-pix_fmt", qsv ? "nv12" : "yuv420p" });
        return a;
    }
}

public interface IEncodingProfileStore
{
    List<EncodingProfile> Load();
    void Save(IReadOnlyList<EncodingProfile> profiles);
}

/// <summary>Built-in profiles live in code, so they can never be overwritten or lost. Only custom ones are saved.</summary>
public sealed class EncodingProfileService
{
    public static readonly IReadOnlyList<EncodingProfile> BuiltIns = new EncodingProfile[]
    {
        new("builtin-best", "Best Quality", "Near-transparent H.264. Larger files, slower.", new() { Quality = 18, Speed = EncodeSpeed.Slow, AudioKbps = 256 }, true),
        new("builtin-1080p", "Balanced 1080p", "Good quality and size for everyday viewing.", new() { Quality = 22, Resolution = VideoResolution.P1080 }, true),
        new("builtin-small", "Small File Size", "H.265, 720p or smaller, to save space.", new() { Codec = VideoCodec.H265, Quality = 28, Resolution = VideoResolution.P720, AllowUpscale = false, AudioKbps = 128 }, true),
        new("builtin-4k", "High Quality 4K", "H.265 at 2160p. Smaller videos are upscaled.", new() { Codec = VideoCodec.H265, Quality = 22, Resolution = VideoResolution.P2160, Speed = EncodeSpeed.Slow, AudioKbps = 256 }, true),
        new("builtin-fast", "Fast Conversion", "Quickest software encode. Larger files.", new() { Quality = 23, Speed = EncodeSpeed.Fastest }, true),
        new("builtin-hw", "Hardware Accelerated", "Uses a working GPU encoder, else software.", new() { Quality = 23, Hardware = HardwarePolicy.PreferHardware }, true),
    };

    private readonly IEncodingProfileStore _store;
    private readonly List<EncodingProfile> _custom = new();

    public EncodingProfileService(IEncodingProfileStore store)
    {
        _store = store;
        foreach (var p in store.Load())
            if (!string.IsNullOrWhiteSpace(p.Id) && EncodingRules.Validate(p.Settings) == null && NameProblem(p.Name) == null
                && All.All(x => x.Id != p.Id))
                _custom.Add(p with { BuiltIn = false, Description = p.Description ?? "" });
    }

    public IReadOnlyList<EncodingProfile> All => BuiltIns.Concat(_custom).ToList();

    /// <summary>Profiles that can run for this format on this FFmpeg. Hardware Accelerated needs real hardware.</summary>
    public IReadOnlyList<EncodingProfile> Available(ConversionPreset p, EngineCapabilities c) =>
        All.Where(x => Encoders.WhyUnavailable(p, x.Settings, c) == null
            && (x.Id != "builtin-hw" || Encoders.Candidates(x.Settings, c).Any(Encoders.Hardware.Contains))).ToList();

    private string? NameProblem(string? name, string? except = null)
    {
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 60 || n.Any(char.IsControl)) return "Enter a name of 1 to 60 characters.";
        return All.Any(p => p.Id != except && string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase)) ? "A profile with that name already exists." : null;
    }

    public (EncodingProfile? Profile, string? Error) Create(string name, EncodingSettings settings)
    {
        if ((NameProblem(name) ?? EncodingRules.Validate(settings)) is { } error) return (null, error);
        var p = new EncodingProfile("custom-" + Guid.NewGuid().ToString("N"), name.Trim(), "Your custom profile.", settings);
        _custom.Add(p);
        return Commit(p, () => _custom.Remove(p));
    }

    public (EncodingProfile? Profile, string? Error) Update(string id, string name, EncodingSettings settings)
    {
        int i = _custom.FindIndex(p => p.Id == id);
        if (i < 0) return (null, "Built-in profiles cannot be changed. Save it as a new profile.");
        if ((NameProblem(name, id) ?? EncodingRules.Validate(settings)) is { } error) return (null, error);
        var old = _custom[i];
        var p = _custom[i] = old with { Name = name.Trim(), Settings = settings };
        return Commit(p, () => _custom[i] = old);
    }

    public (EncodingProfile? Profile, string? Error) Duplicate(string id)
    {
        if (All.FirstOrDefault(p => p.Id == id) is not { } source) return (null, "Profile not found.");
        var stem = source.Name.Length > 45 ? source.Name[..45] : source.Name;
        int n = 1; string name;
        do name = stem + (n == 1 ? " copy" : $" copy {n}"); while (NameProblem(name) != null && ++n < 1000);
        return Create(name, source.Settings);
    }

    public string? Delete(string id)
    {
        int i = _custom.FindIndex(p => p.Id == id);
        if (i < 0) return "Built-in profiles cannot be deleted.";
        var old = _custom[i];
        _custom.RemoveAt(i);
        return Commit(old, () => _custom.Insert(i, old)).Error;
    }

    private (EncodingProfile? Profile, string? Error) Commit(EncodingProfile p, Action undo)
    {
        try { _store.Save(_custom); return (p, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { undo(); return (null, "Could not save profiles: " + ex.Message); }
    }
}
