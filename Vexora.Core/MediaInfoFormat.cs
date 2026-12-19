using System.Globalization;
using System.Text;
namespace Vexora.Core;

/// <summary>
/// Turns raw parser numbers into text people can read. Pure functions, so they are unit tested.
/// The rule everywhere: a value the engine did not report is shown as "Not reported" / "Not available", never as 0 and never guessed.
/// </summary>
public static class MediaInfoFormat
{
    public const string NotAvailable = "Not available";
    public const string NotReported = "Not reported";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---------------------------------------------------------------- sizes, times, rates
    /// <summary>"512 B", "1.5 KB", "2.45 GB". Binary units, labelled the way Windows Explorer labels them.</summary>
    public static string FileSize(long bytes)
    {
        if (bytes < 0) return NotAvailable;
        if (bytes < 1024) return bytes.ToString(Inv) + " B";
        string[] units = { "KB", "MB", "GB", "TB" };
        double v = bytes / 1024.0; int u = 0;
        while (u < units.Length - 1 && Math.Round(v, 2) >= 1024) { v /= 1024; u++; }
        return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.#" : "0.##", Inv) + " " + units[u];
    }

    /// <summary>"01:45:32", or "Not available" when the length is unknown (LibVLC reports -1 or 0).</summary>
    public static string Duration(long ms) => ms > 0 ? TimeFormat.Format(ms) : NotAvailable;

    /// <summary>FrameRateNum / FrameRateDen. Null when either part is zero, so a missing rate is never shown as 0.</summary>
    public static double? FrameRateValue(uint num, uint den)
    {
        if (num == 0 || den == 0) return null;
        double v = (double)num / den;
        return double.IsFinite(v) && v > 0 && v <= 1000 ? v : null;
    }

    /// <summary>"23.976 FPS", "25 FPS", "29.970 FPS". Whole rates have no decimals; fractional rates keep three.</summary>
    public static string FrameRate(uint num, uint den)
    {
        if (FrameRateValue(num, den) is not { } v) return NotReported;
        double whole = Math.Round(v);
        return (Math.Abs(v - whole) < 0.0005 ? whole.ToString("0", Inv) : v.ToString("0.000", Inv)) + " FPS";
    }

    /// <summary>"192 kbps", "8.45 Mbps". Zero means the stream did not report a bitrate.</summary>
    public static string Bitrate(uint bitsPerSecond)
    {
        if (bitsPerSecond == 0) return NotReported;
        if (bitsPerSecond >= 1_000_000) return (bitsPerSecond / 1_000_000.0).ToString("0.##", Inv) + " Mbps";
        if (bitsPerSecond >= 1000) return (bitsPerSecond / 1000.0).ToString("0", Inv) + " kbps";
        return bitsPerSecond.ToString(Inv) + " bps";
    }

    /// <summary>"48 kHz", "44.1 kHz".</summary>
    public static string SampleRate(uint hz)
    {
        if (hz == 0) return NotReported;
        return (hz % 1000 == 0 ? (hz / 1000).ToString(Inv) : (hz / 1000.0).ToString("0.###", Inv)) + " kHz";
    }

    // ---------------------------------------------------------------- picture
    public static string Resolution(uint width, uint height) =>
        width == 0 || height == 0 ? NotReported : $"{width} \u00D7 {height}";

    /// <summary>
    /// SD / HD / Full HD / QHD / 4K UHD / 8K from the real pixel size. Width and height are both considered, so a cinema-cropped
    /// 1920 x 800 picture is still Full HD. The file name is never looked at.
    /// </summary>
    public static string? ResolutionClass(uint width, uint height)
    {
        if (width == 0 || height == 0) return null;
        int byWidth = width >= 7680 ? 5 : width >= 3840 ? 4 : width >= 2560 ? 3 : width >= 1920 ? 2 : width >= 1280 ? 1 : 0;
        int byHeight = height >= 4320 ? 5 : height >= 2160 ? 4 : height >= 1440 ? 3 : height >= 1080 ? 2 : height >= 720 ? 1 : 0;
        return Math.Max(byWidth, byHeight) switch { 5 => "8K", 4 => "4K UHD", 3 => "QHD", 2 => "Full HD", 1 => "HD", _ => "SD" };
    }

    /// <summary>The shape the picture has on screen: pixel width times the sample aspect ratio, divided by the height.</summary>
    public static double? DisplayAspect(uint width, uint height, uint sarNum, uint sarDen)
    {
        if (width == 0 || height == 0) return null;
        double sar = sarNum > 0 && sarDen > 0 ? (double)sarNum / sarDen : 1.0;
        return width * sar / height;
    }

    private static readonly (double Value, string Label)[] KnownAspects =
    {
        (1.0, "1:1"), (5 / 4.0, "5:4"), (4 / 3.0, "4:3"), (3 / 2.0, "3:2"), (16 / 10.0, "16:10"), (5 / 3.0, "5:3"), (16 / 9.0, "16:9"),
        (1.85, "1.85:1"), (2.0, "2:1"), (21 / 9.0, "21:9"), (2.35, "2.35:1"), (2.39, "2.39:1"),
    };

    /// <summary>"16:9", "4:3", "2.39:1", or the plain ratio ("1.82:1") when it matches no common shape.</summary>
    public static string AspectRatio(double? aspect)
    {
        if (aspect is not { } a || !double.IsFinite(a) || a <= 0) return NotReported;
        string? best = null; double bestDiff = 0.012;
        foreach (var (value, label) in KnownAspects)
        {
            double d = Math.Abs(a - value);
            if (d <= bestDiff) { bestDiff = d; best = label; }
        }
        return best ?? a.ToString("0.##", Inv) + ":1";
    }

    public static string AspectRatio(uint width, uint height, uint sarNum, uint sarDen) => AspectRatio(DisplayAspect(width, height, sarNum, sarDen));

    /// <summary>"1:1 (square pixels)", "64:45". SAR 0:0 means the stream did not say.</summary>
    public static string SampleAspect(uint num, uint den)
    {
        if (num == 0 || den == 0) return NotReported;
        uint g = Gcd(num, den);
        num /= g; den /= g;
        return num == den ? "1:1 (square pixels)" : $"{num}:{den}";
    }

    private static uint Gcd(uint a, uint b) { while (b != 0) { uint t = a % b; a = b; b = t; } return a == 0 ? 1 : a; }

    /// <summary>Text for a LibVLC orientation name. "Normal" is returned for the default so callers can decide to hide it.</summary>
    public static string Orientation(string? name) => name switch
    {
        null or "" or "TopLeft" => "Normal",
        "TopRight" => "Flipped horizontally",
        "BottomLeft" => "Flipped vertically",
        "BottomRight" => "Rotated 180\u00B0",
        "LeftTop" => "Transposed",
        "LeftBottom" => "Rotated 90\u00B0 clockwise",
        "RightTop" => "Rotated 90\u00B0 anti-clockwise",
        "RightBottom" => "Anti-transposed",
        _ => name,
    };

    public static bool IsNormalOrientation(string? name) => string.IsNullOrEmpty(name) || name == "TopLeft";

    public static string Projection(string? name)
    {
        if (string.IsNullOrEmpty(name) || name == "Rectangular") return "Rectangular (standard)";
        var parts = new List<string>();
        if (name.Contains("Equirectangular", StringComparison.Ordinal)) parts.Add("360\u00B0 equirectangular");
        if (name.Contains("Cubemap", StringComparison.Ordinal)) parts.Add("Cubemap (standard layout)");
        return parts.Count > 0 ? string.Join(", ", parts) : name;
    }

    public static bool IsStandardProjection(string? name) => string.IsNullOrEmpty(name) || name == "Rectangular";

    // ---------------------------------------------------------------- audio
    /// <summary>
    /// Mono and Stereo are stated plainly. For more channels only the count is a fact: the layout (which speaker is which) is not
    /// reported by LibVLC, so the usual name is offered as a hint ("typically 5.1 Surround"), never as a finding.
    /// </summary>
    public static string Channels(uint channels) => channels switch
    {
        0 => NotReported,
        1 => "Mono",
        2 => "Stereo",
        3 => "3 channels (e.g. 2.1)",
        4 => "4 channels (e.g. quad)",
        5 => "5 channels (e.g. 5.0)",
        6 => "6 channels (typically 5.1 Surround)",
        7 => "7 channels (e.g. 6.1)",
        8 => "8 channels (typically 7.1 Surround)",
        _ => channels.ToString(Inv) + " channels",
    };

    // ---------------------------------------------------------------- codecs
    /// <summary>A FourCC such as 'h264' or 'mp4a' read from the 32-bit code. Non-printable codes are shown in hex. Null for zero.</summary>
    public static string? Fourcc(uint code)
    {
        if (code == 0) return null;
        var chars = new char[4];
        for (int i = 0; i < 4; i++)
        {
            byte b = (byte)((code >> (8 * i)) & 0xFF);
            if (b < 0x20 || b > 0x7E) return "0x" + code.ToString("X8", Inv);
            chars[i] = (char)b;
        }
        var s = new string(chars).TrimEnd();
        return s.Length == 0 ? "0x" + code.ToString("X8", Inv) : s;
    }

    private static bool IsH264(string? fourcc) => string.Equals(fourcc, "h264", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Profile text. LibVLC uses -1 for "unknown". The number is codec specific; it is only given a name where the meaning is
    /// standardised and certain (H.264 profile_idc), otherwise it is shown as a raw value and labelled as such.
    /// </summary>
    public static string? Profile(string? codecFourcc, int profile)
    {
        if (profile < 0) return null;
        if (IsH264(codecFourcc))
        {
            string? n = profile switch
            {
                66 => "Baseline", 77 => "Main", 88 => "Extended", 100 => "High", 110 => "High 10", 122 => "High 4:2:2",
                244 => "High 4:4:4 Predictive", 44 => "CAVLC 4:4:4 Intra", _ => null,
            };
            if (n != null) return $"{n} ({profile})";
        }
        return $"{profile} (codec-specific value)";
    }

    public static string? Level(string? codecFourcc, int level)
    {
        if (level < 0) return null;
        if (IsH264(codecFourcc) && level >= 10) return $"{level / 10}.{level % 10} ({level})";
        return $"{level} (codec-specific value)";
    }

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "English", ["en"] = "English", ["jpn"] = "Japanese", ["ja"] = "Japanese", ["fre"] = "French", ["fra"] = "French", ["fr"] = "French",
        ["ger"] = "German", ["deu"] = "German", ["de"] = "German", ["spa"] = "Spanish", ["es"] = "Spanish", ["ita"] = "Italian", ["it"] = "Italian",
        ["por"] = "Portuguese", ["pt"] = "Portuguese", ["rus"] = "Russian", ["ru"] = "Russian", ["chi"] = "Chinese", ["zho"] = "Chinese", ["zh"] = "Chinese",
        ["kor"] = "Korean", ["ko"] = "Korean", ["ara"] = "Arabic", ["ar"] = "Arabic", ["hin"] = "Hindi", ["hi"] = "Hindi", ["tam"] = "Tamil", ["ta"] = "Tamil",
        ["sin"] = "Sinhala", ["si"] = "Sinhala", ["tur"] = "Turkish", ["tr"] = "Turkish", ["pol"] = "Polish", ["dut"] = "Dutch", ["nld"] = "Dutch",
        ["swe"] = "Swedish", ["nor"] = "Norwegian", ["dan"] = "Danish", ["fin"] = "Finnish", ["heb"] = "Hebrew", ["tha"] = "Thai", ["vie"] = "Vietnamese",
        ["ind"] = "Indonesian", ["ukr"] = "Ukrainian", ["ces"] = "Czech", ["cze"] = "Czech", ["ell"] = "Greek", ["gre"] = "Greek", ["hun"] = "Hungarian",
        ["ron"] = "Romanian", ["rum"] = "Romanian", ["und"] = "Undetermined", ["mul"] = "Multiple languages", ["zxx"] = "No linguistic content",
    };

    /// <summary>The language code as reported, with a name added for the common ones. Null when nothing was reported.</summary>
    public static string? Language(string? raw)
    {
        var code = CleanText(raw, 64, false);
        if (code.Length == 0) return null;
        return LanguageNames.TryGetValue(code, out var name) ? $"{name} ({code})" : code;
    }

    // ---------------------------------------------------------------- text safety
    /// <summary>
    /// Makes tag text safe to show: unified line breaks, no control characters, no NUL or byte-order marks, trimmed.
    /// <paramref name="keepNewLines"/> false turns line breaks into spaces (for single-line values).
    /// </summary>
    public static string CleanText(string? text, int maxLength = int.MaxValue, bool keepNewLines = true)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(Math.Min(text.Length, 512));
        foreach (char c in text)
        {
            if (c == '\n') { sb.Append(keepNewLines ? '\n' : ' '); continue; }
            if (c == '\t') { sb.Append(' '); continue; }
            if (char.IsControl(c) || c == '\uFEFF' || c == '\u2028' || c == '\u2029') continue;
            sb.Append(c);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }

    /// <summary>Cuts long text for display. Returns the text unchanged (truncated = false) when it already fits.</summary>
    public static string Truncate(string text, int max, out bool truncated)
    {
        truncated = text.Length > max;
        if (!truncated) return text;
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;      // never split a surrogate pair
        return text[..cut].TrimEnd() + "\u2026";
    }

    /// <summary>
    /// The title to show. A real title tag wins. LibVLC answers the title query with the file name when there is no tag, so a
    /// title that is only the file name (with or without its extension) is not reported as an embedded title.
    /// </summary>
    public static string ResolveTitle(string? tagTitle, string fileName, out bool fromTag)
    {
        var t = CleanText(tagTitle, 500, false);
        string stem = string.IsNullOrEmpty(fileName) ? "" : Path.GetFileNameWithoutExtension(fileName);
        if (t.Length > 0 && !string.Equals(t, fileName, StringComparison.OrdinalIgnoreCase) && !string.Equals(t, stem, StringComparison.OrdinalIgnoreCase))
        {
            fromTag = true;
            return t;
        }
        fromTag = false;
        return stem.Length > 0 ? stem : fileName;
    }

    /// <summary>A file name that is safe to offer in a Save dialog.</summary>
    public static string SafeFileName(string? text, string fallback)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (char c in text ?? "") sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.');
        return s.Length == 0 ? fallback : (s.Length > 80 ? s[..80].TrimEnd() : s);
    }
}
