using System.Globalization;
using System.Text.RegularExpressions;
namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 3A: video effects and picture adjustments.
// Everything here is plain data plus validation. The real work is done by LibVLC (see IVideoEffects).
// ---------------------------------------------------------------------------------------------

/// <summary>The five values LibVLC's "adjust" video filter understands.</summary>
public readonly record struct PictureValues(float Brightness, float Contrast, float Saturation, int Hue, float Gamma)
{
    // LibVLC 3.x native defaults and supported ranges (libvlc_video_adjust_option_t).
    public const float BrightnessMin = 0f, BrightnessMax = 2f;
    public const float ContrastMin = 0f, ContrastMax = 2f;
    public const float SaturationMin = 0f, SaturationMax = 3f;
    public const int HueMin = -180, HueMax = 180;
    public const float GammaMin = 0.1f, GammaMax = 4f;      // LibVLC accepts 0.01 - 10; the UI keeps to the useful part

    /// <summary>The native, untouched picture.</summary>
    public static readonly PictureValues Original = new(1f, 1f, 1f, 0, 1f);

    public PictureValues Clamped() => new(
        Clean(Brightness, BrightnessMin, BrightnessMax, 1f),
        Clean(Contrast, ContrastMin, ContrastMax, 1f),
        Clean(Saturation, SaturationMin, SaturationMax, 1f),
        Math.Clamp(Hue, HueMin, HueMax),
        Clean(Gamma, GammaMin, GammaMax, 1f));

    public bool Matches(PictureValues o) =>
        Math.Abs(Brightness - o.Brightness) < 0.005f && Math.Abs(Contrast - o.Contrast) < 0.005f &&
        Math.Abs(Saturation - o.Saturation) < 0.005f && Hue == o.Hue && Math.Abs(Gamma - o.Gamma) < 0.005f;

    private static float Clean(float v, float min, float max, float fallback) =>
        float.IsNaN(v) || float.IsInfinity(v) ? fallback : (float)Math.Round(Math.Clamp(v, min, max), 2);
}

/// <summary>Fixed, deterministic picture presets. Each one is just a set of adjust-filter values: no colour grading, no HDR processing.</summary>
public static class PicturePresets
{
    public const string Original = "Original", Custom = "Custom";

    private static readonly (string Name, PictureValues Values)[] Table =
    {
        ("Original", PictureValues.Original),
        ("Cinema",   new PictureValues(0.95f, 1.12f, 0.90f,   0, 1.05f)),
        ("Vivid",    new PictureValues(1.00f, 1.15f, 1.45f,   0, 1.00f)),
        ("Bright",   new PictureValues(1.15f, 1.05f, 1.05f,   0, 1.15f)),
        // LibVLC has no colour-temperature control. Warm and Cool are approximations: a small hue rotation plus a little extra saturation.
        ("Warm",     new PictureValues(1.02f, 1.05f, 1.15f,  -8, 1.00f)),
        ("Cool",     new PictureValues(1.00f, 1.05f, 1.10f,   8, 1.00f)),
    };

    /// <summary>Names for the selector, with "Custom" last.</summary>
    public static IReadOnlyList<string> Names { get; } = Table.Select(t => t.Name).Append(Custom).ToList();

    public static bool TryGet(string? name, out PictureValues values)
    {
        foreach (var t in Table)
            if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) { values = t.Values; return true; }
        values = PictureValues.Original;
        return false;
    }

    /// <summary>The preset whose values equal <paramref name="v"/>, or "Custom".</summary>
    public static string Detect(PictureValues v)
    {
        foreach (var t in Table) if (t.Values.Matches(v)) return t.Name;
        return Custom;
    }
}

public sealed record VideoChoice(string Label, string Value);

/// <summary>The lists offered by the menus and the Video Effects window, plus validation for custom input.</summary>
public static class VideoOptions
{
    public const float ZoomMin = 0.25f, ZoomMax = 4f;

    /// <summary>Value "" = LibVLC default (the media's own aspect ratio).</summary>
    public static readonly IReadOnlyList<VideoChoice> AspectChoices = new VideoChoice[]
    {
        new("Original / Automatic", ""), new("16:9", "16:9"), new("4:3", "4:3"), new("21:9", "21:9"), new("1:1", "1:1"), new("16:10", "16:10"),
    };

    /// <summary>Value "" = no crop.</summary>
    public static readonly IReadOnlyList<VideoChoice> CropChoices = new VideoChoice[]
    {
        new("No crop", ""), new("16:9", "16:9"), new("4:3", "4:3"), new("1:1", "1:1"),
    };

    /// <summary>Zoom factors: 0 = fit to the window (LibVLC's default), otherwise pixels on screen per video pixel (1.0 = original size).</summary>
    public static readonly IReadOnlyList<float> ZoomChoices = new[] { 0f, 1f, 1.25f, 1.5f, 2f };

    /// <summary>
    /// The deinterlace filters built into LibVLC 3.x. LibVLC 3 has no call that lists them or reports whether one worked,
    /// so this is the documented set for the bundled 3.0 engine. "" = off, which is also LibVLC's default.
    /// </summary>
    public static readonly IReadOnlyList<VideoChoice> DeinterlaceChoices = new VideoChoice[]
    {
        new("Disabled (engine default)", ""), new("Blend", "blend"), new("Bob", "bob"), new("Discard", "discard"), new("Linear", "linear"),
        new("Mean", "mean"), new("X", "x"), new("Yadif", "yadif"), new("Yadif (2x)", "yadif2x"), new("Phosphor", "phosphor"), new("IVTC (inverse telecine)", "ivtc"),
    };

    public static string ZoomLabel(float z) => z <= 0 ? "Fit to window" : z.ToString("0.##", CultureInfo.InvariantCulture) + "x";

    // ---- aspect ratio ----
    private static readonly Regex RatioRx = new(@"^\s*(\d{1,4})\s*[:/]\s*(\d{1,4})\s*$", RegexOptions.Compiled);

    /// <summary>Accepts "W:H", "W/H" or a single number such as 2.39. Returns the "W:H" form LibVLC understands.</summary>
    public static bool TryNormalizeRatio(string? text, out string ratio)
    {
        ratio = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        double w, h;
        var m = RatioRx.Match(text);
        if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); }
        else if (double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && x > 0 && x < 100)
        { w = Math.Round(x * 100); h = 100; }
        else return false;
        if (w < 1 || h < 1) return false;
        double r = w / h;
        if (r < 0.2 || r > 10) return false;        // nothing a real screen or video would use
        ratio = $"{(int)w}:{(int)h}";
        return true;
    }

    // ---- crop ----
    private static readonly Regex BorderRx = new(@"^(\d{1,4})\+(\d{1,4})\+(\d{1,4})\+(\d{1,4})$", RegexOptions.Compiled);
    public const int MaxCropPixels = 4000;

    /// <summary>Builds LibVLC's "left+top+right+bottom" pixel-border geometry. When the video size is known the borders must leave at least 16x16 pixels.</summary>
    public static bool TryBuildCrop(int left, int top, int right, int bottom, int videoWidth, int videoHeight, out string geometry, out string error)
    {
        geometry = ""; error = "";
        if (left < 0 || top < 0 || right < 0 || bottom < 0) { error = "Crop values cannot be negative."; return false; }
        if (Math.Max(Math.Max(left, top), Math.Max(right, bottom)) > MaxCropPixels) { error = $"Crop values cannot be larger than {MaxCropPixels} pixels."; return false; }
        if (left + top + right + bottom == 0) { error = "Enter at least one crop value, or choose \"No crop\"."; return false; }
        if (videoWidth > 0 && videoHeight > 0)
        {
            if (left + right > videoWidth - 16) { error = $"Left + right ({left + right}) would leave almost nothing of the {videoWidth}-pixel-wide video."; return false; }
            if (top + bottom > videoHeight - 16) { error = $"Top + bottom ({top + bottom}) would leave almost nothing of the {videoHeight}-pixel-high video."; return false; }
        }
        geometry = $"{left}+{top}+{right}+{bottom}";
        return true;
    }

    /// <summary>True for an already-normalised "W:H" ratio (what this app stores and sends to LibVLC).</summary>
    private static bool IsNormalizedRatio(string value) => TryNormalizeRatio(value, out var r) && r == value;
    public static bool IsValidCrop(string? value) => string.IsNullOrEmpty(value) || (value.Length <= 24 && (IsNormalizedRatio(value) || BorderRx.IsMatch(value)));
    public static bool IsValidAspect(string? value) => string.IsNullOrEmpty(value) || IsNormalizedRatio(value);
    public static bool TryParseBorders(string? geometry, out int l, out int t, out int r, out int b)
    {
        l = t = r = b = 0;
        var m = BorderRx.Match(geometry ?? "");
        if (!m.Success) return false;
        l = int.Parse(m.Groups[1].Value); t = int.Parse(m.Groups[2].Value); r = int.Parse(m.Groups[3].Value); b = int.Parse(m.Groups[4].Value);
        return true;
    }
}

/// <summary>
/// Stored in settings.json under "Video". A file written before Phase 3A has no such section and simply gets these defaults.
/// Picture values are persisted separately from the preset name so the file stays readable and a preset can be redefined later.
/// </summary>
public sealed class VideoSettings
{
    public bool PictureEnabled { get; set; } = true;       // false = LibVLC's adjust filter is switched off; the values below are kept
    public string Preset { get; set; } = PicturePresets.Original;
    public float Brightness { get; set; } = 1f;
    public float Contrast { get; set; } = 1f;
    public float Saturation { get; set; } = 1f;
    public int Hue { get; set; }
    public float Gamma { get; set; } = 1f;

    public float Zoom { get; set; }                         // 0 = fit to window, else pixels per video pixel
    public string AspectRatio { get; set; } = "";           // "" = automatic, else "W:H"
    public string Crop { get; set; } = "";                  // "" = none, else "W:H" or "left+top+right+bottom"
    public string Deinterlace { get; set; } = "";           // "" = off, else a LibVLC deinterlace filter name

    /// <summary>When on, every new video starts with the original picture instead of the saved adjustments.</summary>
    public bool ResetPictureOnNewMedia { get; set; }
    /// <summary>When on, every new video starts with fit-to-window zoom, automatic aspect ratio and no crop.</summary>
    public bool ResetViewOnNewMedia { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public PictureValues Picture
    {
        get => new PictureValues(Brightness, Contrast, Saturation, Hue, Gamma).Clamped();
        set { var v = value.Clamped(); Brightness = v.Brightness; Contrast = v.Contrast; Saturation = v.Saturation; Hue = v.Hue; Gamma = v.Gamma; }
    }

    public const string HdrAuto = "auto", HdrForceSdr = "sdr";
    /// <summary>"auto" leaves the engine to follow the display; "sdr" forces SDR output.</summary>
    public string HdrOutput { get; set; } = HdrAuto;

    /// <summary>LibVLC startup arguments for the HDR choice. Automatic adds nothing, so the engine behaves as before.
    /// Only the Direct3D11 video output reads this option.</summary>
    public List<string> HdrStartupArguments() => HdrOutput == HdrForceSdr ? new() { "--d3d11-hdr-mode=never" } : new();

    public VideoSettings Sanitize()
    {
        HdrOutput = HdrOutput == HdrForceSdr ? HdrForceSdr : HdrAuto;
        var clamped = Picture;                              // reading clamps every value and replaces NaN / infinity
        Picture = clamped;
        Preset = PicturePresets.Detect(clamped);            // the name always follows the values, so a hand-edited file can't show a wrong preset
        Zoom = float.IsNaN(Zoom) || float.IsInfinity(Zoom) || Zoom < VideoOptions.ZoomMin * 0.5f ? 0f
             : (float)Math.Round(Math.Clamp(Zoom, VideoOptions.ZoomMin, VideoOptions.ZoomMax), 2);
        AspectRatio = VideoOptions.IsValidAspect(AspectRatio) ? AspectRatio ?? "" : "";
        Crop = VideoOptions.IsValidCrop(Crop) ? Crop ?? "" : "";
        Deinterlace = VideoOptions.DeinterlaceChoices.Any(c => c.Value == Deinterlace) ? Deinterlace : "";
        return this;
    }
}

/// <summary>
/// What the playback engine offers for video. Implemented over LibVLC in Vexora.Infrastructure; every method is safe to call at any time
/// (no media, audio-only media, a video output that ignores the setting) and reports failure with false instead of throwing.
/// </summary>
public interface IVideoEffects
{
    /// <summary>True while the current media has a video track or an open video output.</summary>
    bool HasVideo { get; }
    /// <summary>Enables or disables the adjust filter and sends the five values.</summary>
    bool ApplyPicture(bool enabled, PictureValues values);
    /// <summary>0 = fit to window; otherwise pixels on screen per video pixel. Not every video output supports scaling.</summary>
    bool SetScale(float scale);
    /// <summary>null or "" = the media's own aspect ratio.</summary>
    bool SetAspectRatio(string? ratio);
    /// <summary>null or "" = no crop.</summary>
    bool SetCrop(string? geometry);
    /// <summary>null or "" = deinterlacing off.</summary>
    bool SetDeinterlace(string? mode);
    /// <summary>Decoded size of the video in pixels, when known.</summary>
    bool TryGetVideoSize(out int width, out int height);
}
