using System.Globalization;
namespace Vexora.Core;

public enum ClipAudioCodec { Aac, Opus, Flac, Mp3 }

/// <summary>Validated choices for one re-encoding attempt of a frame-accurate clip.</summary>
public sealed record ExactEncode(string? VideoEncoder, EncodingSettings Settings, ClipAudioCodec Audio);

/// <summary>Rules of the frame-accurate clip mode, which re-encodes. Lossless clips stay in <see cref="ClipRules"/>.</summary>
public static class ExactClipRules
{
    private static readonly string[] TextSubtitles = { "subrip", "ass", "ssa", "webvtt", "mov_text" };

    public static string AudioEncoder(ClipAudioCodec c) => c switch
    { ClipAudioCodec.Aac => "aac", ClipAudioCodec.Opus => "libopus", ClipAudioCodec.Flac => "flac", _ => "libmp3lame" };

    public static string AudioName(ClipAudioCodec c) => c switch
    { ClipAudioCodec.Aac => "aac", ClipAudioCodec.Opus => "opus", ClipAudioCodec.Flac => "flac", _ => "mp3" };

    private static string VideoName(VideoCodec c) => c switch { VideoCodec.H264 => "h264", VideoCodec.H265 => "hevc", _ => "av1" };

    /// <summary>The codec a source stream has in the output.</summary>
    public static string TargetCodec(ConversionPreset p, MediaStreamInfo s, EncodingSettings e, ClipAudioCodec audio) => s.Type switch
    {
        MediaStreamType.Video => VideoName(e.Codec),
        MediaStreamType.Audio => AudioName(audio),
        MediaStreamType.Subtitle when TextSubtitles.Contains(s.Codec) && RemuxRules.WhyNot(p, s) != null => p.Muxer switch
        { "mp4" or "mov" => "mov_text", "webm" => "webvtt", _ => "subrip" },
        _ => s.Codec,
    };

    /// <summary>Null when the stream can be part of a frame-accurate clip in this container.</summary>
    public static string? WhyNot(ConversionPreset p, MediaStreamInfo s, EncodingSettings e, ClipAudioCodec audio)
    {
        if (RemuxRules.IsSubtitleFile(p)) return "A clip needs a media container, not a subtitle file.";
        if (s.Type is MediaStreamType.Data or MediaStreamType.AttachedPicture)
            return $"Stream {s.Index} ({(s.IsAttachedPicture ? "cover art" : "data")}) cannot be part of a clip. Deselect it.";
        if (s.Type == MediaStreamType.Audio && audio == ClipAudioCodec.Mp3 && s.Channels > 2)
            return $"Stream {s.Index} has {s.Channels} channels and MP3 holds only two. Choose another audio codec.";
        var target = s with { Codec = TargetCodec(p, s, e, audio) };
        return RemuxRules.WhyNot(p, target) == null ? null
            : $"Stream {s.Index} ({s.Type.ToString().ToLowerInvariant()}, {target.Codec}) cannot be written into {p.Name}. Change the codec, the container or the selection.";
    }

    public static string? Validate(RemuxSettings s, EncodingSelection? encoding)
    {
        if (s.Clip == null) return "Frame-accurate mode needs a start and an end.";
        if (encoding == null) return "Frame-accurate mode needs encoding settings.";
        if (!Enum.IsDefined(s.AudioCodec)) return "The audio codec is not recognised.";
        if (s.Streams.Count(x => x.Type == MediaStreamType.Video) > 1) return "Choose only one video stream for a frame-accurate clip.";
        return EncodingRules.Validate(encoding.Settings);
    }

    /// <summary>Every encoder the job needs, or why this FFmpeg cannot do it.</summary>
    public static string? WhyUnavailable(ConversionPreset p, IEnumerable<MediaStreamType> streams, EncodingSettings s, ClipAudioCodec audio, EngineCapabilities c)
    {
        var types = streams.ToHashSet();
        if (!c.Muxers.Contains(p.Muxer)) return $"The installed FFmpeg cannot write {p.Extension} files.";
        if (types.Contains(MediaStreamType.Audio) && !c.Encoders.Contains(AudioEncoder(audio))) return $"The installed FFmpeg has no {AudioName(audio)} encoder.";
        if (types.Contains(MediaStreamType.Video) && Encoders.Candidates(s, c).Count == 0)
            return s.Hardware == HardwarePolicy.RequireHardware ? "No working hardware encoder for this codec." : "The installed FFmpeg has no encoder for this codec.";
        return null;
    }

    /// <summary>
    /// The previous (-1) or next (+1) real frame time, rounded down to the millisecond so FFmpeg never skips the frame.
    /// Uses the file's own timestamps, so it works for variable frame rates. Null when there is no such frame.
    /// </summary>
    public static double? Step(IReadOnlyList<double> frameTimes, double at, int direction)
    {
        static long Ms(double t) => (long)Math.Floor(Math.Max(0, t) * 1000 + 1e-6);
        long now = Ms(at);
        var all = frameTimes.Select(Ms);
        var next = (direction > 0 ? all.Where(t => t > now).Order() : all.Where(t => t < now).OrderDescending()).ToList();
        return next.Count > 0 ? next[0] / 1000.0 : null;
    }

    /// <summary>Things the user should know before spending time on an encode.</summary>
    public static IReadOnlyList<string> Warnings(IReadOnlyList<MediaStreamInfo> streams, EncodingSettings s)
    {
        var list = new List<string>();
        var video = streams.FirstOrDefault(x => x.Type == MediaStreamType.Video);
        if (video?.PixelFormat is { } f && (f.Contains("10") && f != "yuv410p" || f.Contains("12le")))
            list.Add("10/12-bit video is reduced to 8-bit; HDR will not look right.");
        if (video != null && s.Fps > 0)
            list.Add("A chosen frame rate drops or repeats frames; variable frame rate becomes constant.");
        if (video != null && video.FrameRate == null) list.Add("No frame rate is stated, so frame accuracy cannot be guaranteed.");
        if (streams.Any(x => x.Type == MediaStreamType.Subtitle)) list.Add("A subtitle already on screen at the start may be missing.");
        return list;
    }

    /// <summary>
    /// Seek on the input (decoded and trimmed exactly by FFmpeg). A transport stream is instead sought to before the
    /// keyframe and trimmed on the output, because input seeking there can land after the wanted frame.
    /// </summary>
    public static ClipPlan Plan(ClipRange c, Keyframe? key, bool transportStream)
    {
        double length = c.End - c.Start;
        if (!transportStream) return new(c.Start, length, c.Start);
        double seek = Math.Max(0, (key?.Dts ?? c.Start) - 1);
        return new(seek, length, c.Start) { Trim = c.Start - seek };
    }

    public static IEnumerable<string> CodecArguments(ConversionPreset p, RemuxPlan plan)
    {
        var x = plan.Exact!;
        for (int n = 0; n < plan.Streams.Count; n++)
        {
            var s = plan.Streams[n];
            if (s.Type is MediaStreamType.Video or MediaStreamType.Audio) continue;
            var target = TargetCodec(p, s, x.Settings, x.Audio);
            yield return $"-c:{n}";
            yield return target == s.Codec ? "copy" : target == "subrip" ? "srt" : target;
        }
        if (x.VideoEncoder != null)
        {
            foreach (var a in EncodingArguments.Video(x.Settings, x.VideoEncoder)) yield return a;
            // Keep each frame's own timestamp; a chosen frame rate is applied by the filter instead.
            if (x.Settings.Fps == 0)
            {
                // A fine encoder time base: the default 1/fps rounds a small start offset up to a frame and loses the last one.
                yield return "-fps_mode"; yield return "passthrough";
                yield return "-enc_time_base:v"; yield return "1/90000";
            }
            if (x.Settings.Codec == VideoCodec.H265 && p.Muxer is "mp4" or "mov") { yield return "-tag:v"; yield return "hvc1"; }
        }
        if (plan.Streams.Any(s => s.Type == MediaStreamType.Audio))
        {
            yield return "-c:a"; yield return AudioEncoder(x.Audio);
            if (x.Audio != ClipAudioCodec.Flac) { yield return "-b:a"; yield return x.Settings.AudioKbps.ToString(CultureInfo.InvariantCulture) + "k"; }
            // Trimming can leave a tiny first chunk, which some FFmpeg versions take as FLAC's block size and reject.
            if (x.Audio == ClipAudioCodec.Flac) { yield return "-af"; yield return "asetnsamples=n=4096:p=0"; }
            // libopus refuses side-channel layouts such as 5.1(side).
            if (x.Audio == ClipAudioCodec.Opus) { yield return "-af"; yield return "aformat=channel_layouts=7.1|5.1|stereo|mono"; }
        }
    }
}
