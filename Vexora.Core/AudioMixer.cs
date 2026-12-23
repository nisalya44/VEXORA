namespace Vexora.Core;

/// <summary>Phase 7N. The values match LibVLC 3's audio output channel; <see cref="Original"/> means VEXORA forces nothing.</summary>
public enum ChannelMode { Original = 0, Stereo = 1, ReverseStereo = 2, Left = 3, Right = 4, DolbySurround = 5 }

/// <summary>Speaker positions in the order VLC 3.0's "remap" filter numbers them (modules/audio_filter/channel_mixer/remap.c).</summary>
public enum Speaker { FrontLeft, Centre, FrontRight, RearLeft, RearCentre, RearRight, SideLeft, SideRight, Lfe }

public sealed class AudioMixerSettings
{
    public const int SpeakerCount = 9;
    private static readonly string[] OptionNames =
        { "left", "center", "right", "rearleft", "rearcenter", "rearright", "middleleft", "middleright", "lfe" };

    /// <summary>Applied live, and again for every new media.</summary>
    public int ChannelMode { get; set; }
    /// <summary>Startup only. Index = input speaker, value = output speaker.</summary>
    public int[] Routing { get; set; } = Identity();
    /// <summary>Startup only. Lowers the level when several inputs share one output.</summary>
    public bool Normalize { get; set; } = true;

    public static int[] Identity() => Enumerable.Range(0, SpeakerCount).ToArray();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCustomRouting => !Clean(Routing).SequenceEqual(Identity());

    private static int[] Clean(int[]? map) =>
        map is { Length: SpeakerCount } ? map.Select((v, i) => v is >= 0 and < SpeakerCount ? v : i).ToArray() : Identity();

    public AudioMixerSettings Sanitize()
    {
        if (!Enum.IsDefined((ChannelMode)ChannelMode)) ChannelMode = 0;
        Routing = Clean(Routing);
        return this;
    }

    /// <summary>LibVLC startup options for the routing matrix. Empty for the original routing, so the filter is not loaded at all.</summary>
    public List<string> RemapArguments()
    {
        var a = new List<string>();
        if (!HasCustomRouting) return a;
        var map = Clean(Routing);
        for (int i = 0; i < SpeakerCount; i++) a.Add($"--aout-remap-channel-{OptionNames[i]}={map[i]}");
        a.Add(Normalize ? "--aout-remap-normalize" : "--no-aout-remap-normalize");
        return a;
    }

    /// <summary>Is the routing filter shipped with this copy of LibVLC?</summary>
    public static bool RemapPluginExists(string appDirectory)
    {
        try
        {
            var root = Path.Combine(appDirectory, "libvlc");
            return Directory.Exists(root) && Directory.EnumerateFiles(root, "libremap_plugin.dll", SearchOption.AllDirectories).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
