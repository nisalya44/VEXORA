namespace Vexora.Core;

/// <summary>
/// Phase 7E: 0-400 % volume. Up to 100 % the engine gets the same number as before. Above that, LibVLC 3.0's Windows
/// outputs (mmdevice, DirectSound) cube the volume and apply the part above 1.0 as software gain on the samples
/// (modules/audio_output/mmdevice.c, VolumeSetLocked). So a linear gain of G is requested with 100 × cube root of G.
/// </summary>
public static class VolumeBoost
{
    public const int Max = 400, Nominal = 100;
    private const int EngineMax = 158;          // 1.58³ = 3.94×; 159 would already pass 4×

    public static int Clamp(int percent) => Math.Clamp(percent, 0, Max);

    public static int ToEngine(int percent)
    {
        percent = Clamp(percent);
        return percent <= Nominal ? percent : Math.Min(EngineMax, (int)Math.Round(100 * Math.Cbrt(percent / 100.0)));
    }

    public static int FromEngine(int engine) =>
        engine <= Nominal ? Math.Max(0, engine) : Clamp((int)Math.Round(Math.Pow(engine / 100.0, 3) * 100));

    /// <summary>The software gain applied to the samples for a user volume (1 up to 100 %).</summary>
    public static double Gain(int percent) => Math.Pow(Math.Max(Nominal, ToEngine(percent)) / 100.0, 3);

    public static string Describe(int percent) =>
        percent > Nominal ? $"Volume {percent}% (boost, loud audio may distort)" : $"Volume {percent}%";
}

/// <summary>
/// "Extra Loud" for small speakers, built on LibVLC's equalizer. Its preamp is unity at 12 dB and tops out at 20 dB (+8 dB,
/// 2.5×). The bands cut the deep bass small speakers cannot play, which only uses up headroom, and lift the range the ear hears best.
/// </summary>
public static class ExtraLoud
{
    public const float Preamp = 20;
    private static readonly float[] Voicing = { -8, -4, 0, 1, 2, 3, 2, 0, 0, 0 };     // 60 Hz ... 16 kHz

    /// <summary>The equalizer to apply: the user's own curve (flat when it is off) plus the Extra Loud lift.</summary>
    public static EqSettings Apply(EqSettings? user)
    {
        var result = new EqSettings { Enabled = true, Preamp = Preamp };
        for (int i = 0; i < EqSettings.BandCount; i++)
            result.Gains[i] = Math.Clamp((user is { Enabled: true } ? user.Gains[i] : 0) + Voicing[i], -20, 20);
        return result;
    }
}
