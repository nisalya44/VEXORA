namespace Vexora.Core;

/// <summary>Recolours the orange parts of the in-app logo to the accent colour. The Windows icon is never touched.</summary>
public static class LogoTint
{
    public const string OriginalAccent = "#F97316";   // the Orange accent shows the artwork exactly as supplied
    private const double BaseHue = 24.6, BaseSaturation = 0.91, BaseValue = 0.98;

    /// <summary>Changes BGRA pixels in place. Alpha, the white play triangle and the dark disc keep their look.</summary>
    public static void Apply(byte[] bgra, byte red, byte green, byte blue)
    {
        var (hue, saturation, value) = ToHsv(red, green, blue);
        double sScale = Math.Min(1.1, saturation / BaseSaturation);
        double vScale = Math.Clamp(value / BaseValue, 0.65, 1);
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            var (h, s, v) = ToHsv(bgra[i + 2], bgra[i + 1], bgra[i]);
            if (s < 0.05) continue;
            // keep each pixel's distance from the base hue, so the gradient survives
            double offset = (h - BaseHue + 540) % 360 - 180;
            var (r, g, b) = FromHsv((hue + offset + 360) % 360, Math.Min(1, s * sScale), v * (s > 0.3 ? vScale : 1));
            bgra[i] = b; bgra[i + 1] = g; bgra[i + 2] = r;
        }
    }

    private static (double H, double S, double V) ToHsv(byte r, byte g, byte b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double h = d == 0 ? 0 : max == r ? 60 * ((g - b) / d) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        return ((h + 360) % 360, max == 0 ? 0 : d / max, max / 255);
    }

    private static (byte R, byte G, byte B) FromHsv(double h, double s, double v)
    {
        double F(int n) { double k = (n + h / 60) % 6; return v - v * s * Math.Max(0, Math.Min(Math.Min(k, 4 - k), 1)); }
        static byte B(double x) => (byte)Math.Round(Math.Clamp(x, 0, 1) * 255);
        return (B(F(5)), B(F(3)), B(F(1)));
    }
}
