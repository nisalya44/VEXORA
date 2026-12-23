using System.Globalization;
using System.Text.RegularExpressions;
namespace Vexora.Core;

/// <summary>VLC-style interface, audio, video, subtitle and codec options.</summary>
public sealed class EngineSettings
{
    public static readonly string[] Decoders = { "", "none", "d3d11va", "dxva2" };            // "" = automatic
    public static readonly string[] ReplayGainModes = { "", "track", "album" };
    public static readonly string[] Encodings = { "", "UTF-8", "Windows-1250", "Windows-1251", "Windows-1252", "Windows-1256", "ISO-8859-1" };
    public static readonly int[] CacheChoices = { 0, 300, 1000, 3000, 10000 };               // ms, 0 = engine default

    // interface
    public bool ShowControlsInFullscreen { get; set; } = true;
    public bool PauseWhenMinimized { get; set; }
    public bool StartVideoFullscreen { get; set; }
    public bool SaveRecentItems { get; set; } = true;
    // audio
    public bool EnableAudio { get; set; } = true;
    public bool AlwaysDefaultVolume { get; set; }
    public bool TimeStretch { get; set; } = true;
    public bool NormalizeVolume { get; set; }
    public double NormalizeLevel { get; set; } = 2;
    public int ReplayGain { get; set; }
    public string AudioLanguage { get; set; } = "";
    // video and subtitles
    public bool EnableVideo { get; set; } = true;
    public bool EnableSubtitles { get; set; } = true;
    public string SubtitleLanguage { get; set; } = "";
    public int SubtitleEncoding { get; set; }
    public string SubtitleFont { get; set; } = "";
    // input and codecs
    public int HardwareDecoding { get; set; }
    public bool FastSeek { get; set; }
    public int SkipLoopFilter { get; set; }          // 0 none ... 4 all
    public bool PreloadMkv { get; set; } = true;
    public int NetworkCacheMs { get; set; }
    public string HttpProxy { get; set; } = "";
    public bool RtspTcp { get; set; }

    public static string CleanLanguage(string? s) => Keep(s, @"[^A-Za-z,\- ]", 40);
    public static string CleanFont(string? s) => Keep(s, @"[^\p{L}\p{N} \-]", 60);
    private static string Keep(string? s, string remove, int max)
    {
        var t = Regex.Replace(s ?? "", remove, "").Trim();
        return t.Length > max ? t[..max] : t;
    }

    /// <summary>Only a plain http(s) proxy. Addresses with a user name or password are refused: settings are not encrypted.</summary>
    public static string CleanProxy(string? s) =>
        Uri.TryCreate((s ?? "").Trim(), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") && u.UserInfo.Length == 0
            ? u.GetLeftPart(UriPartial.Authority) : "";

    public EngineSettings Sanitize()
    {
        NormalizeLevel = double.IsFinite(NormalizeLevel) ? Math.Clamp(NormalizeLevel, 0.5, 10) : 2;
        if (ReplayGain < 0 || ReplayGain >= ReplayGainModes.Length) ReplayGain = 0;
        if (SubtitleEncoding < 0 || SubtitleEncoding >= Encodings.Length) SubtitleEncoding = 0;
        if (HardwareDecoding < 0 || HardwareDecoding >= Decoders.Length) HardwareDecoding = 0;
        SkipLoopFilter = Math.Clamp(SkipLoopFilter, 0, 4);
        if (!CacheChoices.Contains(NetworkCacheMs)) NetworkCacheMs = 0;
        AudioLanguage = CleanLanguage(AudioLanguage);
        SubtitleLanguage = CleanLanguage(SubtitleLanguage);
        SubtitleFont = CleanFont(SubtitleFont);
        HttpProxy = CleanProxy(HttpProxy);
        return this;
    }

    /// <summary>Audio output options. LibVLC only reads these when it starts, so a change needs a restart.</summary>
    /// <param name="mixer">Phase 7N speaker routing; pass it only when the remap plugin exists.</param>
    public List<string> StartupArguments(AudioMixerSettings? mixer = null)
    {
        var a = new List<string>();
        if (!TimeStretch) a.Add("--no-audio-time-stretch");
        var routing = mixer?.RemapArguments() ?? new List<string>();
        // LibVLC keeps only one --audio-filter, so every filter goes into the same list.
        var filters = new List<string>();
        if (routing.Count > 0) filters.Add("remap");
        if (NormalizeVolume) filters.Add("normvol");
        if (filters.Count > 0) a.Add("--audio-filter=" + string.Join(':', filters));
        if (NormalizeVolume) a.Add("--norm-max-level=" + NormalizeLevel.ToString("0.##", CultureInfo.InvariantCulture));
        a.AddRange(routing);
        if (ReplayGain > 0) a.Add("--audio-replay-gain-mode=" + ReplayGainModes[ReplayGain]);
        return a;
    }

    /// <summary>Options added to each file or stream as it opens.</summary>
    public List<string> MediaOptions(bool lowEnd = false)
    {
        var o = new List<string>();
        if (!EnableAudio) o.Add(":no-audio");
        if (!EnableVideo) o.Add(":no-video");
        if (!EnableSubtitles) o.Add(":no-spu");
        if (AudioLanguage.Length > 0) o.Add(":audio-language=" + AudioLanguage);
        if (SubtitleLanguage.Length > 0) o.Add(":sub-language=" + SubtitleLanguage);
        if (SubtitleEncoding > 0) o.Add(":subsdec-encoding=" + Encodings[SubtitleEncoding]);
        if (SubtitleFont.Length > 0) o.Add(":freetype-font=" + SubtitleFont);
        if (HardwareDecoding > 0) o.Add(":avcodec-hw=" + Decoders[HardwareDecoding]);
        if (FastSeek) o.Add(":input-fast-seek");
        // Low-end mode only fills in what the user left alone. These matter when the CPU has to decode the video itself.
        int skip = lowEnd && SkipLoopFilter == 0 ? 4 : SkipLoopFilter;
        if (skip > 0) o.Add(":avcodec-skiploopfilter=" + skip);
        if (lowEnd) o.Add(":avcodec-fast");
        if (!PreloadMkv) o.Add(":no-mkv-preload-local-dir");
        if (NetworkCacheMs > 0) o.Add(":network-caching=" + NetworkCacheMs);
        if (HttpProxy.Length > 0) o.Add(":http-proxy=" + HttpProxy);
        if (RtspTcp) o.Add(":rtsp-tcp");
        return o;
    }
}
