using System.Globalization;
namespace Vexora.Core;

/// <summary>
/// 0-400 % volume, or 0-800 % with Extra Loud. The percentage is linear amplitude (200 % = 2x = +6.02 dB).
/// LibVLC 3.0's Windows outputs (mmdevice, DirectSound) cube the engine volume and apply the part above 1.0 as software
/// gain on the samples (modules/audio_output/mmdevice.c, VolumeSetLocked), so a gain of G is requested with
/// 100 x cube root of G. 800 % is engine value 200, exactly 8x. Engine values are whole numbers, so other steps
/// are within 0.3 dB from 10 % up.
/// </summary>
public static class VolumeBoost
{
    public const int Max = 800, NormalMax = 400, Nominal = 100;

    public static int MaxFor(bool extraLoud) => extraLoud ? Max : NormalMax;
    public static int Clamp(int percent) => Math.Clamp(percent, 0, Max);
    public static int Clamp(int percent, bool extraLoud) => Math.Clamp(percent, 0, MaxFor(extraLoud));

    public static int ToEngine(int percent) => (int)Math.Round(100 * Math.Cbrt(Clamp(percent) / 100.0));

    public static int FromEngine(int engine) => Clamp((int)Math.Round(Math.Pow(Math.Max(0, engine) / 100.0, 3) * 100));

    /// <summary>The linear gain the engine really applies for a user volume.</summary>
    public static double Gain(int percent) => Math.Pow(ToEngine(percent) / 100.0, 3);

    /// <summary>Gain of a percentage in dB; negative infinity when muted.</summary>
    public static double Decibels(int percent) =>
        Clamp(percent) == 0 ? double.NegativeInfinity : 20 * Math.Log10(Clamp(percent) / 100.0);

    public static string GainText(int percent) =>
        Clamp(percent) == 0 ? "Muted" : Decibels(percent).ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) + " dB";

    public static string Describe(int percent) =>
        $"Volume {percent}%  |  Gain {GainText(percent)}" + (percent > Nominal ? " (loud audio may distort)" : "");
}
