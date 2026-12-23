using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace Vexora.Core;

// Subtitle burn-in: render one subtitle track into the picture and re-encode.

/// <summary>Replacement appearance for text subtitles. Sizes are relative to a 288 line tall picture.</summary>
public sealed record BurnStyle
{
    public string Font { get; init; } = "Arial";
    public int Size { get; init; } = 18;
    /// <summary>Colours are RRGGBB.</summary>
    public string Color { get; init; } = "FFFFFF";
    public string OutlineColor { get; init; } = "000000";
    public double Outline { get; init; } = 1.5;
    public double Shadow { get; init; } = 0.5;
    public bool Box { get; init; }
    public int BoxOpacity { get; init; } = 60;
    /// <summary>Numeric keypad layout: 2 is bottom centre, 8 is top centre.</summary>
    public int Alignment { get; init; } = 2;
    public int Margin { get; init; } = 14;
}

/// <summary>A file as it was when chosen, so a later change is detected.</summary>
public sealed record BurnFile(string Path, long Size, string Sha256);

public sealed record BurnSettings
{
    /// <summary>Null for an embedded track. For VobSub this is the .idx file and Companion the .sub.</summary>
    public BurnFile? External { get; init; }
    public BurnFile? Companion { get; init; }
    /// <summary>Absolute stream index, in the video or in the external file.</summary>
    public int Stream { get; init; }
    public string Codec { get; init; } = "";
    public string? Language { get; init; }
    /// <summary>Size of the video when queued.</summary>
    public long SourceSize { get; init; }
    /// <summary>Positive shows subtitles later.</summary>
    public double DelaySeconds { get; init; }
    /// <summary>Null keeps the original styling. Ignored for picture subtitles.</summary>
    public BurnStyle? Style { get; init; }
    public bool KeepTrack { get; init; }
}

/// <summary>Everything the engine needs for one attempt.</summary>
public sealed record BurnPlan(BurnSettings Settings, SourceProbe Source, EncodingSettings Encoding, string Encoder, double ExternalStart);

public static class BurnRules
{
    public const double MaxDelay = 3600;
    private static readonly string[] Text = { "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text", "microdvd", "subviewer", "subviewer1", "sami", "mpl2", "jacosub", "stl", "realtext", "vplayer", "pjs" };
    private static readonly string[] Bitmap = { "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub" };

    public static readonly IReadOnlyList<ConversionPreset> Formats = new[] { ("mp4", "mp4"), ("mkv", "matroska") }
        .Select(f => new ConversionPreset("burn-" + f.Item1, $"Burn subtitles ({f.Item1.ToUpperInvariant()})", "." + f.Item1, f.Item2, true, true,
            new[] { "libx264", "aac" }, Array.Empty<string>())).ToList();

    public static bool IsBurnPreset(ConversionPreset p) => p.Id.StartsWith("burn-", StringComparison.Ordinal);
    public static bool IsText(string codec) => Text.Contains(codec);
    public static bool IsBitmap(string codec) => Bitmap.Contains(codec);

    private static string DecoderName(string codec) => codec switch
    {
        "hdmv_pgs_subtitle" => "pgssub", "dvd_subtitle" => "dvdsub", "dvb_subtitle" => "dvbsub", _ => codec,
    };

    /// <summary>Why this FFmpeg cannot burn a codec, or null.</summary>
    public static string? WhyNot(string codec, EngineCapabilities c)
    {
        if (!IsText(codec) && !IsBitmap(codec)) return $"VEXORA cannot render '{codec}' subtitles.";
        var decoder = DecoderName(codec);
        if (!c.Decoders.Contains(decoder) && !(codec == "subrip" && c.Decoders.Contains("srt")))
            return $"The installed FFmpeg has no decoder for {codec} subtitles.";
        if (IsText(codec) && !c.Filters.Contains("subtitles"))
            return "The installed FFmpeg has no 'subtitles' filter (it was built without libass), so it cannot burn text subtitles.";
        if (IsBitmap(codec) && (!c.Filters.Contains("overlay") || !c.Filters.Contains("scale")))
            return "The installed FFmpeg has no overlay filter, so it cannot burn picture subtitles.";
        return null;
    }

    public static string? Validate(BurnSettings b)
    {
        if (b.Stream < 0 || (!IsText(b.Codec) && !IsBitmap(b.Codec))) return "Choose a subtitle track that can be burned.";
        if (!double.IsFinite(b.DelaySeconds) || Math.Abs(b.DelaySeconds) > MaxDelay) return "The delay must be within one hour.";
        if (b.KeepTrack && b.External != null) return "Only an embedded track can also be kept as a selectable track.";
        if (b.Style is { } s)
        {
            static bool Hex(string v) => Regex.IsMatch(v, @"\A[0-9A-Fa-f]{6}\z");
            if (s.Font.Trim().Length == 0 || s.Font.Length > 100 || s.Font.Any(c => c == ',' || char.IsControl(c))) return "Enter a font name without commas.";
            if (s.Size is < 6 or > 100) return "Font size must be 6 to 100.";
            if (!Hex(s.Color) || !Hex(s.OutlineColor)) return "Colours must be six hex digits, for example FFFFFF.";
            if (!(s.Outline is >= 0 and <= 10) || !(s.Shadow is >= 0 and <= 10)) return "Outline and shadow must be 0 to 10.";
            if (s.BoxOpacity is < 0 or > 100 || s.Alignment is < 1 or > 9 || s.Margin is < 0 or > 140) return "A style value is out of range.";
        }
        return null;
    }

    // ---- external files ----

    public static readonly IReadOnlyList<string> Extensions = new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup" };

    public static BurnFile Identify(string path)
    {
        using var stream = File.OpenRead(path);
        return new(path, stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    /// <summary>Checks a chosen file and finds its companion.</summary>
    public static (BurnFile? File, BurnFile? Companion, string? Error) ReadExternal(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (!Extensions.Contains(ext)) return (null, null, "That subtitle file type is not supported.");
            if (!System.IO.File.Exists(path)) return (null, null, "The subtitle file was not found.");
            if (new FileInfo(path).Length == 0) return (null, null, "The subtitle file is empty.");
            string? companion = null;
            if (ext == ".sub" && System.IO.File.Exists(Path.ChangeExtension(path, ".idx"))) { companion = path; path = Path.ChangeExtension(path, ".idx"); ext = ".idx"; }
            else if (ext == ".idx")
            {
                companion = Path.ChangeExtension(path, ".sub");
                if (!System.IO.File.Exists(companion)) return (null, null, "The matching .sub file is missing next to the .idx file.");
            }
            else if (ext == ".sub")
            {
                var head = new byte[4];
                using (var s = System.IO.File.OpenRead(path)) s.ReadAtLeast(head, 4, false);
                if (head is [0, 0, 1, 0xBA]) return (null, null, "This is a VobSub picture file. Its .idx file is missing.");
            }
            bool text = ext is ".srt" or ".ass" or ".ssa" or ".vtt" || (ext == ".sub" && companion == null);
            if (text && SubtitleRules.TextProblem(path) is { } bad) return (null, null, bad);
            if (new FileInfo(path).Length > 512L * 1024 * 1024) return (null, null, "The subtitle file is too large.");
            return (Identify(path), companion == null ? null : Identify(companion), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null, "The subtitle file could not be read: " + ex.Message);
        }
    }

    public static string? Changed(BurnFile? f)
    {
        if (f == null) return null;
        if (!System.IO.File.Exists(f.Path)) return $"The subtitle file is missing: {Path.GetFileName(f.Path)}";
        var now = Identify(f.Path);
        return now.Size == f.Size && now.Sha256 == f.Sha256 ? null : "The subtitle file changed since it was chosen. Add it again.";
    }

    // ---- ASS editing (only ever our temporary copy) ----

    private static string AssColor(string rgb, int alpha = 0) => $"&H{alpha:X2}{rgb[4..6]}{rgb[2..4]}{rgb[..2]}".ToUpperInvariant();

    public static string ApplyStyle(string ass, BurnStyle style)
    {
        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        var res = Regex.Match(ass, @"^PlayResY:\s*(\d+)", RegexOptions.Multiline);
        double k = (res.Success && int.Parse(res.Groups[1].Value, CultureInfo.InvariantCulture) is > 0 and var y ? y : 288) / 288.0;
        var lines = ass.Replace("\r\n", "\n").Split('\n');
        string[] fields = Array.Empty<string>();
        bool styles = false, v4 = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith('[')) { styles = line.Contains("Styles]", StringComparison.OrdinalIgnoreCase); v4 = line.Trim().Equals("[V4 Styles]", StringComparison.OrdinalIgnoreCase); }
            else if (styles && line.StartsWith("Format:")) fields = line[7..].Split(',').Select(f => f.Trim()).ToArray();
            else if (styles && line.StartsWith("Style:"))
            {
                var values = line[6..].TrimStart().Split(',');
                if (values.Length != fields.Length) continue;
                void Set(string name, string value) { int at = Array.IndexOf(fields, name); if (at >= 0) values[at] = value; }
                // Old SSA files number their alignment differently.
                int align = !v4 ? style.Alignment : ((style.Alignment - 1) % 3 + 1) + (style.Alignment >= 7 ? 4 : style.Alignment >= 4 ? 8 : 0);
                Set("Fontname", style.Font.Trim()); Set("Fontsize", N(style.Size * k));
                Set("PrimaryColour", AssColor(style.Color)); Set("SecondaryColour", AssColor(style.Color));
                var box = AssColor(style.OutlineColor, (100 - style.BoxOpacity) * 255 / 100);
                Set("OutlineColour", style.Box ? box : AssColor(style.OutlineColor)); Set("TertiaryColour", style.Box ? box : AssColor(style.OutlineColor));
                Set("BackColour", style.Box ? box : AssColor("000000", 0x80));
                Set("BorderStyle", style.Box ? "3" : "1");
                Set("Outline", N((style.Box ? Math.Max(style.Outline, 1) : style.Outline) * k)); Set("Shadow", N(style.Box ? 0 : style.Shadow * k));
                Set("Alignment", align.ToString(CultureInfo.InvariantCulture)); Set("MarginV", N(Math.Round(style.Margin * k)));
                lines[i] = "Style: " + string.Join(',', values);
            }
            // Inline appearance tags would win over the chosen style. Positions, italics and bold stay.
            else if (line.StartsWith("Dialogue:"))
                lines[i] = Regex.Replace(line, @"\\(fn[^\\}]*|fs\d+(\.\d+)?|[1-4]?c&H[0-9A-Fa-f]*&?|[1-4]a&H[0-9A-Fa-f]*&?|alpha&H[0-9A-Fa-f]*&?|[xy]?bord[\d.]+|[xy]?shad-?[\d.]+|an\d)", "");
        }
        return string.Join('\n', lines);
    }

    /// <summary>Whether at least one line would be on screen during the video, after the delay.</summary>
    public static bool AnyVisible(string ass, double delay, double? duration)
    {
        foreach (Match m in Regex.Matches(ass, @"^Dialogue:[^,]*,(\d+):(\d\d):(\d\d(?:\.\d+)?),(\d+):(\d\d):(\d\d(?:\.\d+)?),", RegexOptions.Multiline))
        {
            double At(int g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) * 3600 + int.Parse(m.Groups[g + 1].Value, CultureInfo.InvariantCulture) * 60
                + double.Parse(m.Groups[g + 2].Value, CultureInfo.InvariantCulture);
            if (At(4) + delay > 0 && (duration is not > 0 || At(1) + delay < duration)) return true;
        }
        return false;
    }

    // ---- streams and arguments ----

    /// <summary>
    /// How long the video plays. Matroska stores the end timestamp, not the length, and a subtitle track
    /// can claim to last for weeks, so the video stream is asked first and a late start is taken off.
    /// </summary>
    public static double? Length(SourceProbe s)
    {
        double? end = Picture(s)?.Seconds ?? s.Seconds;
        return !s.IsTransportStream && s.StartSeconds > 1 && end > s.StartSeconds ? end - s.StartSeconds : end;
    }

    public static MediaStreamInfo? Picture(SourceProbe s) => s.Streams.FirstOrDefault(x => x.Type == MediaStreamType.Video);

    private static bool AudioFits(string muxer, string codec) => muxer == "mp4"
        ? codec is "aac" or "mp3" or "ac3" or "eac3" or "alac"
        : codec is not ("pcm_bluray" or "pcm_dvd" or "unknown");

    /// <summary>Subtitle tracks the output keeps (with the codec to use), in order.</summary>
    public static IReadOnlyList<(MediaStreamInfo Stream, string Codec)> Kept(BurnPlan plan, string muxer)
    {
        var list = new List<(MediaStreamInfo, string)>();
        foreach (var s in plan.Source.Streams.Where(x => x.Type == MediaStreamType.Subtitle))
        {
            if (plan.Settings.External == null && s.Index == plan.Settings.Stream && !plan.Settings.KeepTrack) continue;
            if (muxer == "mp4") { if (IsText(s.Codec)) list.Add((s, "mov_text")); }
            else if (s.Codec is "subrip" or "ass" or "ssa" or "webvtt" or "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle") list.Add((s, "copy"));
            else if (IsText(s.Codec)) list.Add((s, "srt"));
        }
        return list;
    }

    /// <summary>
    /// FFmpeg arguments, run with the private work folder as the current directory: subtitle inputs use
    /// fixed relative names, so no user path ever goes into a filter string.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string source, string output, ConversionPreset p, BurnPlan plan, string? bitmapInput)
    {
        static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        var b = plan.Settings;
        var video = Picture(plan.Source)!;
        var codec = EncodingArguments.Video(plan.Encoding, plan.Encoder).ToList();
        int vf = codec.IndexOf("-vf");
        var after = codec[vf + 1];
        codec.RemoveRange(vf, 2);

        var a = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:1", "-protocol_whitelist", "file", "-i", "file:" + source };
        string graph;
        if (bitmapInput != null)
        {
            // FFmpeg moves every input to start at zero, so an external file gets its own start time back.
            double offset = b.DelaySeconds + (b.External != null ? plan.ExternalStart : 0);
            a.AddRange(new[] { "-protocol_whitelist", "file", "-itsoffset", N(offset), "-i", b.External != null ? bitmapInput : "file:" + source });
            graph = $"[1:{b.Stream}]scale={video.Width}:{video.Height}:force_original_aspect_ratio=decrease[s];"
                + $"[0:{video.Index}][s]overlay=x=(W-w)/2:y=(H-h)/2:eof_action=pass,{after}[v]";
        }
        else
        {
            var burn = "subtitles=filename=sub.ass:fontsdir=fonts";
            if (b.DelaySeconds != 0) burn = $"setpts=PTS-({N(b.DelaySeconds)})/TB,{burn},setpts=PTS+({N(b.DelaySeconds)})/TB";
            graph = $"[0:{video.Index}]{burn},{after}[v]";
        }
        a.AddRange(new[] { "-filter_complex", graph, "-map", "[v]", "-map", "0:a?" });
        var kept = Kept(plan, p.Muxer);
        foreach (var (s, _) in kept) a.AddRange(new[] { "-map", "0:" + s.Index.ToString(CultureInfo.InvariantCulture) });
        if (p.Muxer == "matroska" && kept.Count > 0) a.AddRange(new[] { "-map", "0:t?", "-c:t", "copy" });
        a.AddRange(codec);
        var audio = plan.Source.Streams.Where(x => x.Type == MediaStreamType.Audio).ToList();
        for (int n = 0; n < audio.Count; n++)
            a.AddRange(AudioFits(p.Muxer, audio[n].Codec) ? new[] { $"-c:a:{n}", "copy" }
                : new[] { $"-c:a:{n}", "aac", $"-b:a:{n}", plan.Encoding.AudioKbps + "k" });
        for (int n = 0; n < kept.Count; n++) a.AddRange(new[] { $"-c:s:{n}", kept[n].Codec, $"-disposition:s:{n}", "0" });
        a.AddRange(new[] { "-map_metadata", "0", "-map_chapters", "0" });
        if (p.Muxer == "mp4")
        {
            if (plan.Encoding.Codec == VideoCodec.H265) a.AddRange(new[] { "-tag:v", "hvc1" });
            a.AddRange(new[] { "-movflags", "+faststart" });
        }
        a.AddRange(new[] { "-f", p.Muxer, "-y", "file:" + output });
        return a;
    }
}
