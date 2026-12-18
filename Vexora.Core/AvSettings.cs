using System.Text.RegularExpressions;
namespace Vexora.Core;

public record TrackInfo(int Id, string Name);
public record AudioDeviceInfo(string Id, string Name);

public class EqSettings
{
    public const int BandCount = 10;
    public bool Enabled { get; set; }
    public int Preset { get; set; } = -1;          // index into LibVLC's built-in presets, -1 = flat / custom
    public float Preamp { get; set; }
    public float[] Gains { get; set; } = new float[BandCount];

    public EqSettings Clone() => new() { Enabled = Enabled, Preset = Preset, Preamp = Preamp, Gains = (float[])Gains.Clone() };
}

public class SubtitleStyle
{
    public int FontSize { get; set; }                // pixels, 0 = automatic
    public string Color { get; set; } = "#FFFFFF";   // #RRGGBB
    public bool Bold { get; set; }
    public int Outline { get; set; } = 4;            // 0 none, 2 thin, 4 normal, 6 thick
    public bool Shadow { get; set; }
    public int BackgroundOpacity { get; set; }       // 0 = no background box, 255 = solid black
    public int Margin { get; set; }                  // extra distance from the bottom edge, pixels

    public SubtitleStyle Clone() => (SubtitleStyle)MemberwiseClone();
}

public class AppSettings
{
    public string? AudioDevice { get; set; }
    public EqSettings Eq { get; set; } = new();
    public SubtitleStyle Subtitle { get; set; } = new();

    /// <summary>Replaces anything missing or out of range with defaults so a damaged file can never break playback.</summary>
    public AppSettings Sanitize()
    {
        Eq ??= new EqSettings();
        Subtitle ??= new SubtitleStyle();
        if (Eq.Gains == null || Eq.Gains.Length != EqSettings.BandCount) Eq.Gains = new float[EqSettings.BandCount];
        for (int i = 0; i < Eq.Gains.Length; i++) Eq.Gains[i] = Clean(Eq.Gains[i]);
        Eq.Preamp = Clean(Eq.Preamp);
        if (Eq.Preset < -1 || Eq.Preset > 1000) Eq.Preset = -1;
        var s = Subtitle;
        s.FontSize = Math.Clamp(s.FontSize, 0, 120);
        if (s.Color == null || !Regex.IsMatch(s.Color, "^#[0-9A-Fa-f]{6}$")) s.Color = "#FFFFFF";
        s.Outline = s.Outline is 0 or 2 or 4 or 6 ? s.Outline : 4;
        s.BackgroundOpacity = Math.Clamp(s.BackgroundOpacity, 0, 255);
        s.Margin = Math.Clamp(s.Margin, 0, 400);
        if (string.IsNullOrWhiteSpace(AudioDevice)) AudioDevice = null;
        return this;
    }

    private static float Clean(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0 : Math.Clamp(v, -20f, 20f);
}
