using System.Globalization;
namespace Vexora.Core;

public enum AudioChannels { Original, Mono, Stereo }

/// <summary>One audio stream of a source. <see cref="Index"/> is FFmpeg's absolute stream index; <see cref="Track"/> counts audio only, from 1.</summary>
public sealed record AudioTrackInfo(int Index, int Track, string Codec)
{
    public string? Language { get; init; }
    public string? Title { get; init; }
    public int Channels { get; init; }
    public string? ChannelLayout { get; init; }
    public int? SampleRate { get; init; }
    public int? Kbps { get; init; }
    public double? Seconds { get; init; }
    public bool IsDefault { get; init; }
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public string Describe()
    {
        var parts = new List<string> { $"Track {Track} (stream {Index})", Language ?? "unknown language" };
        if (Title != null) parts.Add(Title);
        parts.Add(Codec);
        if (Channels > 0) parts.Add(ChannelLayout ?? Channels + " ch");
        if (SampleRate is { } r) parts.Add(r + " Hz");
        if (Kbps is { } k) parts.Add(k + " kbps");
        if (Seconds is { } s) parts.Add(TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture));
        if (IsDefault) parts.Add("default");
        return string.Join("  •  ", parts);
    }
}

/// <summary>The track a job was queued for. The extra fields detect a file that changed since.</summary>
public sealed record AudioTrackPick(int Index, string Codec, int Channels, string? Language, string? Title)
{
    public static AudioTrackPick From(AudioTrackInfo s) => new(s.Index, s.Codec, s.Channels, s.Language, s.Title);
    public bool Matches(AudioTrackInfo s) => From(s) == this;
}

/// <summary>Typed extraction options. The bitrate is deliberately not here: it is <see cref="EncodingSettings.AudioKbps"/>.</summary>
public sealed record AudioExportSettings
{
    public AudioTrackPick? Track { get; init; }
    /// <summary>0 keeps the source rate where the format allows it.</summary>
    public int SampleRate { get; init; }
    public AudioChannels Channels { get; init; }
    public bool KeepMetadata { get; init; } = true;
    public bool KeepArtwork { get; init; } = true;
}

public sealed record AudioPlan(ConversionPreset Preset, IReadOnlyList<string> Notes, string? Error = null);

public static class AudioRules
{
    public static readonly IReadOnlyList<int> SampleRates = new[] { 0, 22050, 32000, 44100, 48000, 96000 };
    private static readonly string[] TagKeys = { "title", "artist", "album", "album_artist", "track", "date", "genre", "language", "description", "comment" };

    public static bool IsAudioFormat(ConversionPreset p) => !p.Video && p.Audio && !p.IsCopy;
    public static bool ArtworkSupported(ConversionPreset p) => p.Id is "mp3" or "m4a" or "flac";

    public static IReadOnlyList<int> RatesFor(ConversionPreset p) => p.Id switch
    {
        "opus" => new[] { 0, 48000 },
        "mp3" or "ogg" => SampleRates.Where(r => r <= 48000).ToArray(),
        _ => SampleRates,
    };

    public static string? Validate(AudioExportSettings s, ConversionPreset p)
    {
        if (!IsAudioFormat(p)) return "Audio extraction needs an audio format.";
        if (s.Track is not { Index: >= 0 }) return "Choose an audio track.";
        if (!Enum.IsDefined(s.Channels)) return "That channel option is not recognised.";
        if (!RatesFor(p).Contains(s.SampleRate)) return $"{p.Extension} files cannot use {s.SampleRate} Hz.";
        return null;
    }

    private static string? DefaultLayout(int channels) => channels switch
    {
        3 => "3.0", 4 => "quad", 5 => "5.0", 6 => "5.1", 7 => "6.1", 8 => "7.1", _ => null,
    };

    /// <summary>The highest bitrate the encoder accepts, measured against FFmpeg. Null when there is no practical limit.</summary>
    private static int? MaxKbps(string id, int rate, int channels) => id switch
    {
        "mp3" when rate is > 0 and <= 24000 => 160,
        "opus" when channels == 1 => 256,
        "ogg" when channels == 1 => rate is > 0 and <= 16000 ? 96 : rate is > 0 and <= 22050 ? 64 : rate is > 0 and <= 32000 ? 160 : 192,
        "ogg" when channels == 2 => rate is > 0 and <= 22050 ? 160 : null,
        _ => null,
    };

    /// <summary>
    /// Adds sample rate, channels, mapping and metadata to an audio preset.
    /// <paramref name="strict"/>: the bitrate was chosen for this export, so an impossible one is refused, not lowered.
    /// </summary>
    public static AudioPlan Plan(ConversionPreset p, AudioExportSettings? s, AudioTrackInfo? track, SourceProbe source, bool strict)
    {
        var args = p.Args.ToList();
        var notes = new List<string>();
        int sourceChannels = track?.Channels ?? 0;
        // Never upmix: a mono source stays mono even when stereo was asked for.
        int target = s?.Channels switch { AudioChannels.Mono => 1, AudioChannels.Stereo => 2, _ => 0 };
        int channels = target > 0 && (sourceChannels == 0 || sourceChannels > target) ? target : sourceChannels;
        if (channels != sourceChannels && channels > 0) args.AddRange(new[] { "-ac", channels.ToString(CultureInfo.InvariantCulture) });
        if (p.Id == "mp3" && channels > 2) { notes.Add($"MP3 holds at most 2 channels, so {channels} were mixed to stereo."); channels = 2; args.AddRange(new[] { "-ac", "2" }); }
        // AAC, Opus and Vorbis need a named layout. Some files only say "6 channels", which the encoder refuses.
        if (channels > 2 && p.Id is "m4a" or "aac" or "opus" or "ogg" && track?.ChannelLayout is null or "unknown" && DefaultLayout(channels) is { } layout)
            args.AddRange(new[] { "-af", "aresample=ochl=" + layout });
        // libopus also rejects layouts such as 5.1(side), so ask for the nearest one it accepts.
        else if (p.Id == "opus" && channels > 2) args.AddRange(new[] { "-af", "aformat=channel_layouts=7.1|6.1|5.1|5.0|quad|3.0|stereo|mono" });

        int rate = s?.SampleRate ?? 0;
        if (rate == 0 && p.Id == "ogg" && track?.SampleRate > 48000) { rate = 48000; notes.Add("OGG Vorbis output was resampled to 48000 Hz."); }
        if (rate > 0) args.AddRange(new[] { "-ar", rate.ToString(CultureInfo.InvariantCulture) });
        int effective = rate > 0 ? rate : track?.SampleRate ?? 0;

        int b = args.IndexOf("-b:a");
        if (b >= 0 && int.TryParse(args[b + 1].TrimEnd('k'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kbps))
        {
            string? limit = null; int use = kbps;
            if (MaxKbps(p.Id, effective, channels) is { } max && kbps > max) { use = max; limit = $"at most {max} kbps"; }
            else if (p.Id == "ogg" && channels > 2 && kbps < 128) { use = 128; limit = "at least 128 kbps"; }
            if (limit != null)
            {
                if (strict) return new(p, notes, $"{p.Extension} allows {limit} for this sample rate and channel count.");
                args[b + 1] = use + "k";
                notes.Add($"Bitrate changed to {use} kbps, which this format requires here.");
            }
        }

        if (s == null) return new(p with { Args = args }, notes);

        if (s.KeepMetadata) AddMetadata(args, p, track!, source);
        else args.AddRange(new[] { "-map_metadata", "-1", "-map_metadata:s:a", "-1", "-map_chapters", "-1" });

        int? cover = null;
        if (s.KeepArtwork && source.CoverIndex != null)
        {
            if (!ArtworkSupported(p)) notes.Add($"Cover art not kept: VEXORA cannot store it in {p.Extension} files.");
            else if (source.CoverCodec is not ("mjpeg" or "png")) notes.Add("Cover art not kept: only JPEG and PNG are supported.");
            else cover = source.CoverIndex;
        }
        return new(p with { Args = args, AudioStream = track!.Index, CoverStream = cover }, notes);
    }

    private static void AddMetadata(List<string> args, ConversionPreset p, AudioTrackInfo track, SourceProbe source)
    {
        var index = track.Index.ToString(CultureInfo.InvariantCulture);
        bool global = source.Tags.Keys.Any(k => TagKeys.Contains(k, StringComparer.OrdinalIgnoreCase));
        // Ogg keeps its tags on the stream; other containers keep them on the file.
        args.AddRange(new[] { "-map_metadata", global ? "0" : "0:s:" + index });
        if (p.Id is "ogg" or "opus" && global) args.AddRange(new[] { "-map_metadata:s:a:0", "0:g" });
        if (track.Language != null)
            args.AddRange(new[] { "-metadata:s:a:0", "language=" + track.Language, "-metadata", "language=" + track.Language });
    }

    /// <summary>Tags the source has that the output does not. Compared after conversion, never assumed.</summary>
    public static IReadOnlyList<string> MissingTags(SourceProbe source, AudioTrackInfo track, SourceProbe output)
    {
        static Dictionary<string, string> Merge(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string>? second)
        {
            var d = new Dictionary<string, string>(first, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in second ?? new Dictionary<string, string>()) d.TryAdd(k, v);
            return d;
        }
        bool global = source.Tags.Keys.Any(k => TagKeys.Contains(k, StringComparer.OrdinalIgnoreCase));
        var want = Merge(global ? source.Tags : track.Tags, null);
        if (track.Language != null) want["language"] = track.Language;
        var got = Merge(output.Tags, output.AudioTracks.FirstOrDefault()?.Tags);
        return TagKeys.Where(k => want.TryGetValue(k, out var v) && !(got.TryGetValue(k, out var o) && o == v)).ToList();
    }

    /// <summary>File name without extension, such as "Film_track2_sin".</summary>
    public static string OutputStem(string source, AudioTrackInfo track)
    {
        var language = new string((track.Language ?? "").Where(char.IsAsciiLetterOrDigit).Take(8).ToArray());
        return $"{Path.GetFileNameWithoutExtension(source)}_track{track.Track}" + (language.Length > 0 ? "_" + language : "");
    }
}
