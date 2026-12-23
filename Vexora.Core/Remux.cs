using System.Globalization;
namespace Vexora.Core;

public enum MediaStreamType { Video, Audio, Subtitle, AttachedPicture, Attachment, Data }

/// <summary>One stream of a source. <see cref="Index"/> is FFmpeg's absolute stream index.</summary>
public sealed record MediaStreamInfo(int Index, MediaStreamType Type, string Codec)
{
    public string? Profile { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    public bool IsAttachedPicture => Type == MediaStreamType.AttachedPicture;
    public double? Seconds { get; init; }
    public double? StartSeconds { get; init; }
    public int? Kbps { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? FrameRate { get; init; }
    public string? PixelFormat { get; init; }
    public int? Channels { get; init; }
    public string? ChannelLayout { get; init; }
    public int? SampleRate { get; init; }
    /// <summary>All dispositions FFprobe reports as set, such as "hearing_impaired".</summary>
    public IReadOnlyList<string> Dispositions { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public string Describe()
    {
        var p = new List<string> { Codec + (Profile is { } pr && pr != "unknown" ? $" ({pr})" : "") };
        if (Language != null) p.Add(Language);
        if (Title != null) p.Add(Title);
        if (Width > 0) p.Add($"{Width}x{Height}");
        if (FrameRate is { } f) p.Add(f.ToString("0.###", CultureInfo.InvariantCulture) + " fps");
        if (PixelFormat != null && Type == MediaStreamType.Video) p.Add(PixelFormat);
        if (Channels > 0) p.Add(ChannelLayout ?? Channels + " ch");
        if (SampleRate is { } r) p.Add(r + " Hz");
        if (Kbps is { } k) p.Add(k + " kbps");
        if (Seconds is { } s) p.Add(TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture));
        if (Tags.TryGetValue("filename", out var name)) p.Add(name);
        if (IsDefault) p.Add("DEFAULT");
        if (IsForced) p.Add("FORCED");
        return string.Join("  •  ", p);
    }
}

/// <summary>The stream a job was queued for. The extra fields detect a file that changed since.</summary>
public sealed record RemuxStreamPick(int Index, MediaStreamType Type, string Codec, string? Language, string? Title)
{
    public static RemuxStreamPick From(MediaStreamInfo s) => new(s.Index, s.Type, s.Codec, s.Language, s.Title);
}

/// <summary>Snapshot of one remux. The target container is the job's preset id.</summary>
public sealed record RemuxSettings
{
    public IReadOnlyList<RemuxStreamPick> Streams { get; init; } = Array.Empty<RemuxStreamPick>();
    public bool KeepMetadata { get; init; } = true;
    public bool KeepChapters { get; init; } = true;
    /// <summary>Null copies the whole file.</summary>
    public ClipRange? Clip { get; init; }
    /// <summary>Re-encode the clip for exact boundaries. False, as in older saved jobs, is a lossless stream copy.</summary>
    public bool FrameAccurate { get; init; }
    public ClipAudioCodec AudioCodec { get; init; }
    /// <summary>Changed metadata fields. Null for every job that is not a metadata edit.</summary>
    public IReadOnlyDictionary<string, string>? TagEdits { get; init; }
    /// <summary>A cover art change. Null for every other job.</summary>
    public ArtworkEdit? Artwork { get; init; }
    /// <summary>A chapter edit. Null for every other job.</summary>
    public ChapterEdit? Chapters { get; init; }
    /// <summary>A subtitle track edit. Null for every other job.</summary>
    public SubtitleEdit? Subtitles { get; init; }
}

/// <summary>What the engine needs to build the arguments: validated streams in source order.</summary>
public sealed record RemuxPlan(IReadOnlyList<MediaStreamInfo> Streams, bool KeepMetadata, bool KeepChapters)
{
    public ClipPlan? Clip { get; init; }
    /// <summary>Null means stream copy.</summary>
    public ExactEncode? Exact { get; init; }
    /// <summary>Set for a metadata edit.</summary>
    public TagPlan? Edit { get; init; }
    /// <summary>Set for a cover art change.</summary>
    public ArtworkPlan? Art { get; init; }
    /// <summary>Set for a chapter edit.</summary>
    public ChapterPlan? Chapters { get; init; }
    /// <summary>Set for a subtitle track edit.</summary>
    public SubtitlePlan? Subtitles { get; init; }
}

public static class RemuxRules
{
    private static ConversionPreset Container(string id, string name, string ext, string muxer) =>
        new(id, name, ext, muxer, false, false, Array.Empty<string>(), Array.Empty<string>());

    public static readonly IReadOnlyList<ConversionPreset> Containers = new[]
    {
        Container("remux-mkv", "MKV (Matroska)", ".mkv", "matroska"),
        Container("remux-mp4", "MP4", ".mp4", "mp4"),
        Container("remux-mov", "MOV (QuickTime)", ".mov", "mov"),
        Container("remux-webm", "WebM", ".webm", "webm"),
        Container("remux-ts", "MPEG-TS", ".ts", "mpegts"),
        Container("remux-srt", "SRT subtitle file", ".srt", "srt"),
        Container("remux-ass", "ASS subtitle file", ".ass", "ass"),
        Container("remux-vtt", "WebVTT subtitle file", ".vtt", "webvtt"),
    };

    public static IReadOnlyList<ConversionPreset> Available(EngineCapabilities c) => Containers.Where(p => c.Muxers.Contains(p.Muxer)).ToList();
    public static bool IsContainer(ConversionPreset p) => p.Id.StartsWith("remux-", StringComparison.Ordinal);
    public static bool IsSubtitleFile(ConversionPreset p) => p.Id is "remux-srt" or "remux-ass" or "remux-vtt";

    // Deliberately conservative: a codec is listed only where the combination is well supported.
    private sealed record Allowed(string[] Video, string[] Audio, string[] Subtitle, string[] Picture, bool Attachments = false);

    private static readonly Dictionary<string, Allowed> Policy = new()
    {
        ["remux-mkv"] = new(
            new[] { "h264", "hevc", "av1", "vp8", "vp9", "mpeg4", "mpeg2video", "mpeg1video", "vc1", "theora", "prores", "mjpeg", "ffv1", "msmpeg4v3" },
            new[] { "aac", "mp3", "mp2", "ac3", "eac3", "dts", "truehd", "flac", "opus", "vorbis", "alac", "pcm_s16le", "pcm_s24le", "pcm_s32le", "pcm_f32le" },
            new[] { "subrip", "ass", "ssa", "webvtt", "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle" },
            // No cover art: a stream copy into Matroska turns it into an ordinary video stream.
            Array.Empty<string>(), true),
        ["remux-mp4"] = new(new[] { "h264", "hevc", "av1", "vp9", "mpeg4", "mpeg2video" }, new[] { "aac", "mp3", "ac3", "eac3", "alac" },
            new[] { "mov_text" }, new[] { "mjpeg", "png" }),
        ["remux-mov"] = new(new[] { "h264", "hevc", "mpeg4", "prores", "mjpeg" }, new[] { "aac", "mp3", "ac3", "alac", "pcm_s16le", "pcm_s24le" },
            new[] { "mov_text" }, Array.Empty<string>()),
        ["remux-webm"] = new(new[] { "vp8", "vp9", "av1" }, new[] { "opus", "vorbis" }, new[] { "webvtt" }, Array.Empty<string>()),
        ["remux-ts"] = new(new[] { "h264", "hevc", "mpeg2video", "mpeg1video" }, new[] { "aac", "mp3", "mp2", "ac3", "eac3" },
            new[] { "dvb_subtitle" }, Array.Empty<string>()),
        ["remux-srt"] = new(Array.Empty<string>(), Array.Empty<string>(), new[] { "subrip" }, Array.Empty<string>()),
        ["remux-ass"] = new(Array.Empty<string>(), Array.Empty<string>(), new[] { "ass", "ssa" }, Array.Empty<string>()),
        ["remux-vtt"] = new(Array.Empty<string>(), Array.Empty<string>(), new[] { "webvtt" }, Array.Empty<string>()),
    };

    /// <summary>Null when the stream can be copied into the container, otherwise why it cannot.</summary>
    public static string? WhyNot(ConversionPreset p, MediaStreamInfo s)
    {
        if (!Policy.TryGetValue(p.Id, out var a)) return "That is not a remux container.";
        bool ok = s.Type switch
        {
            MediaStreamType.Video => a.Video.Contains(s.Codec),
            MediaStreamType.Audio => a.Audio.Contains(s.Codec),
            MediaStreamType.Subtitle => a.Subtitle.Contains(s.Codec),
            MediaStreamType.AttachedPicture => a.Picture.Contains(s.Codec),
            MediaStreamType.Attachment => a.Attachments,
            _ => false,
        };
        if (ok) return null;
        var what = s.Type == MediaStreamType.AttachedPicture ? "cover art" : s.Type.ToString().ToLowerInvariant();
        return $"Stream {s.Index} ({what}, {s.Codec}) cannot be copied into {p.Name}. Deselect it or choose another container.";
    }

    public static IReadOnlyList<MediaStreamInfo> Recommended(ConversionPreset p, SourceProbe source)
    {
        var fits = source.Streams.Where(s => WhyNot(p, s) == null).OrderBy(s => s.Index);
        return IsSubtitleFile(p) ? fits.Take(1).ToList() : fits.ToList();
    }

    public static string? Validate(RemuxSettings s, ConversionPreset p)
    {
        if (!IsContainer(p)) return "Remuxing needs a remux container.";
        if (s.Streams is not { Count: > 0 }) return "Choose at least one stream.";
        if (SubtitleRules.IsSubtitlePreset(p) != (s.Subtitles != null)) return "The subtitle settings do not suit this format.";
        if (s.Subtitles != null) return s.Clip != null || s.FrameAccurate || s.TagEdits != null || s.Artwork != null || s.Chapters != null
            ? "A subtitle edit cannot be combined with another change." : SubtitleRules.Validate(s.Subtitles, p);
        if (ChapterEditRules.IsChapterPreset(p) != (s.Chapters != null)) return "The chapter settings do not suit this format.";
        if (s.Chapters != null) return s.Clip != null || s.FrameAccurate || s.TagEdits != null || s.Artwork != null
            ? "A chapter edit cannot be combined with another change." : null;     // Plan checks the chapters
        if (MetadataRules.IsTagPreset(p) != (s.TagEdits != null)) return "The metadata settings do not suit this format.";
        if (s.TagEdits != null && (s.Clip != null || s.FrameAccurate)) return "A metadata edit cannot also cut or re-encode.";
        if (s.TagEdits != null) return MetadataRules.Validate(s.TagEdits, p);
        if (ArtworkRules.IsArtPreset(p) != (s.Artwork != null)) return "The artwork settings do not suit this format.";
        if (s.Artwork != null && (s.Clip != null || s.FrameAccurate)) return "An artwork change cannot also cut or re-encode.";
        if (s.Artwork != null) return ArtworkRules.Validate(s.Artwork, p);
        if (s.Streams.Any(x => x == null || x.Index < 0) || s.Streams.Select(x => x.Index).Distinct().Count() != s.Streams.Count)
            return "The stream selection is not valid.";
        if (IsSubtitleFile(p) && s.Streams.Count != 1) return "A subtitle file holds exactly one subtitle stream.";
        if (s.Streams.All(x => x.Type is MediaStreamType.Attachment or MediaStreamType.AttachedPicture))
            return "Choose a video, audio or subtitle stream as well.";
        if (s.Clip != null)
        {
            if (IsSubtitleFile(p)) return "A clip needs a media container, not a subtitle file.";
            if (!s.Streams.Any(x => x.Type is MediaStreamType.Video or MediaStreamType.Audio)) return "A clip needs a video or audio stream.";
            if (s.Streams.Any(x => x.Type == MediaStreamType.AttachedPicture)) return "Cover art cannot be copied into a clip. Deselect it.";
        }
        return null;
    }

    /// <summary>Checks the selection against the file as it is now.</summary>
    public static (RemuxPlan? Plan, string? Error) Plan(ConversionPreset p, RemuxSettings s, SourceProbe source,
        EncodingSelection? encoding = null)
    {
        if (Validate(s, p) is { } bad) return (null, bad);
        if (s.TagEdits != null) return MetadataRules.Plan(p, s, source);
        if (s.Artwork != null) return ArtworkRules.Plan(p, s, source);
        if (s.Chapters != null) return ChapterEditRules.Plan(p, s, source);
        if (s.Subtitles != null) return SubtitleRules.Plan(p, s, source);
        if (s.FrameAccurate && ExactClipRules.Validate(s, encoding) is { } exact) return (null, exact);
        var chosen = new List<MediaStreamInfo>();
        foreach (var pick in s.Streams.OrderBy(x => x.Index))
        {
            var now = source.Streams.FirstOrDefault(x => x.Index == pick.Index);
            if (now == null || RemuxStreamPick.From(now) != pick) return (null, $"Stream {pick.Index} changed or is no longer there. Add the file again.");
            var why = s.FrameAccurate ? ExactClipRules.WhyNot(p, now, encoding!.Settings, s.AudioCodec) : WhyNot(p, now);
            if (why != null) return (null, why);
            chosen.Add(now);
        }
        return (new RemuxPlan(chosen, s.KeepMetadata && !IsSubtitleFile(p), s.KeepChapters && !IsSubtitleFile(p)), null);
    }

    private static bool Timed(MediaStreamInfo s) => s.Type is MediaStreamType.Video or MediaStreamType.Audio;

    /// <summary>The longest selected video or audio stream, or null when that cannot be known.</summary>
    public static double? Expected(RemuxPlan plan, SourceProbe source)
    {
        var timed = plan.Streams.Where(Timed).ToList();
        if (timed.Count == 0) return null;
        if (timed.All(s => s.Seconds != null)) return timed.Max(s => s.Seconds);
        return source.Streams.Where(Timed).All(timed.Contains) ? source.Seconds : null;
    }

    /// <summary>Compares the real output with the plan. An error means the output must be thrown away.</summary>
    public static (string? Error, IReadOnlyList<string> Notes) Verify(ConversionPreset p, RemuxPlan plan, SourceProbe source, SourceProbe output)
    {
        if (plan.Edit is { } edit) return MetadataRules.Verify(p, edit, source, output);
        if (plan.Art is { } art) return ArtworkRules.Verify(p, art, source, output);
        if (plan.Chapters is { } chapters) return ChapterEditRules.Verify(p, chapters, source, output);
        if (plan.Subtitles != null) return SubtitleRules.Verify(p, plan, source, output);
        var notes = new List<string>();
        // MP4 and MOV store chapters as an extra data track; that is not an unselected stream.
        var got = output.Streams.Where(s => !(s.Type == MediaStreamType.Data && s.Codec == "bin_data" && plan.KeepChapters
            && p.Muxer is "mp4" or "mov" && source.ChapterCount > 0)).OrderBy(s => s.Index).ToList();
        if (got.Count != plan.Streams.Count) return ($"The output has {got.Count} streams instead of {plan.Streams.Count}.", notes);

        foreach (var type in Enum.GetValues<MediaStreamType>())
        {
            var want = plan.Streams.Where(s => s.Type == type).ToList();
            var have = got.Where(s => s.Type == type).ToList();
            if (want.Count != have.Count) return ($"The output is missing a selected {type} stream or has an extra one.", notes);
            for (int i = 0; i < want.Count; i++)
            {
                var (w, h) = (want[i], have[i]);
                var codec = plan.Exact is { } x ? ExactClipRules.TargetCodec(p, w, x.Settings, x.Audio) : w.Codec;
                if (codec != h.Codec) return ($"Stream {w.Index} should be {codec} but is {h.Codec}.", notes);
                var lost = new List<string>();
                bool file = IsSubtitleFile(p);
                if (w.Language != null && w.Language != h.Language) lost.Add("language");
                if (w.Title != null && w.Title != h.Title) lost.Add("title");
                if (w.IsDefault != h.IsDefault && !file) lost.Add(w.IsDefault ? "default flag" : "non-default state");
                if (w.IsForced && !h.IsForced) lost.Add("forced flag");
                if (lost.Count > 0) notes.Add($"Stream {w.Index}: {string.Join(", ", lost)} not kept.");
            }
        }

        if (plan.Clip is { } clip)
        {
            var video = got.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            var audio = got.Where(s => s.Type == MediaStreamType.Audio).Min(s => s.StartSeconds);
            if (video?.StartSeconds - audio > 1.5) return ("The picture would start late: this file cannot be trimmed cleanly by stream copy.", notes);
            // A selected stream may end before the requested end.
            var timed = plan.Streams.Where(Timed).ToList();
            double end = plan.Exact == null ? clip.Seek + clip.Length : clip.ActualStart + clip.Length;
            if (timed.All(s => s.Seconds != null)) end = Math.Min(end, timed.Max(s => s.Seconds!.Value));
            double want = end - clip.ActualStart;
            // A subtitle still on screen at the cut stretches the file's duration, so measure picture and sound.
            if ((got.Where(Timed).Max(s => s.Seconds) ?? output.Seconds) is not { } length) return ("The clip has no readable duration.", notes);
            if (want <= 0 || Math.Abs(length - want) > 1.5 && plan.Exact == null) return ($"The clip duration is wrong ({length:0.0}s, expected about {Math.Max(0, want):0.0}s).", notes);
            // A stream that begins after the cut point keeps that delay, so compare with the source's own offset.
            double Delay(MediaStreamInfo s) => Math.Max(0, (s.StartSeconds ?? source.StartSeconds) - source.StartSeconds - clip.ActualStart);
            if (plan.Exact != null && video?.StartSeconds is { } v && audio is { } a
                && plan.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video) is { } from
                && plan.Streams.Where(s => s.Type == MediaStreamType.Audio).Select(Delay).DefaultIfEmpty().Min() is var soundDelay
                && Math.Abs(v - a - (Delay(from) - soundDelay)) > 0.15)
                return ($"Picture and sound are out of step by {Math.Abs(v - a - (Delay(from) - soundDelay)):0.00}s.", notes);
            // Matroska stream lengths are whole seconds, so an exact clip is judged by the file duration and frame count.
            // A subtitle may stretch the file duration.
            if (plan.Exact != null && !got.Any(s => s.Type == MediaStreamType.Subtitle)
                && output.Seconds is { } total && Math.Abs(total - want) > 0.25)
                return ($"The clip duration is wrong ({total:0.00}s, expected {want:0.00}s).", notes);
            if (plan.Exact != null) length = output.Seconds ?? length;
            notes.Add($"Clip begins at {ClipRules.Format(clip.ActualStart)} and lasts {ClipRules.Format(length)}.");
        }
        else if (Expected(plan, source) is { } expected)
        {
            double slack = Math.Max(2, expected * 0.02);
            if (output.Seconds is not { } seconds) return ("The output has no readable duration.", notes);
            if (seconds < expected - slack) return ($"The output is incomplete ({seconds:0}s of {expected:0}s).", notes);
            if (source.Seconds is { } all && seconds > all + slack) return ($"The output duration is wrong ({seconds:0}s, source {all:0}s).", notes);
        }
        else if (plan.Streams.Any(Timed)) notes.Add("Duration could not be checked: the source does not state it per stream.");

        if (plan.KeepMetadata)
        {
            var missing = source.Tags.Where(t => t.Key.ToLowerInvariant() is "title" or "artist" or "album" or "album_artist" or "track" or "date" or "genre" or "comment" or "description")
                .Where(t => !(output.Tags.TryGetValue(t.Key, out var v) && v == t.Value)).Select(t => t.Key.ToLowerInvariant()).ToList();
            if (missing.Count > 0) notes.Add("Metadata not kept: " + string.Join(", ", missing) + ".");
        }
        if (plan.KeepChapters && plan.Clip != null && source.ChapterCount > 0)
            notes.Add($"Chapters inside the clip: {output.ChapterCount}.");
        else if (plan.KeepChapters && source.ChapterCount > 0 && output.ChapterCount != source.ChapterCount)
            notes.Add($"Chapters not fully kept ({output.ChapterCount} of {source.ChapterCount}).");
        return (null, notes);
    }
}
