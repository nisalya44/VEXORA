using System.Globalization;
namespace Vexora.Core;

public enum ConversionState { Idle, Preparing, Converting, Validating, Completed, Failed, Cancelled }

public sealed record ConversionPreset(
    string Id, string Name, string Extension, string Muxer, bool Video, bool Audio,
    IReadOnlyList<string> Encoders, IReadOnlyList<string> Args)
{
    /// <summary>A video made from an audio-only source: its cover art if it has one, otherwise a black screen.</summary>
    public bool FromAudio { get; init; }
    public bool IsCopy => Encoders.Count == 0;
    /// <summary>Set for one extraction: the absolute stream to take. Null maps the first audio stream.</summary>
    public int? AudioStream { get; init; }
    /// <summary>Embedded artwork to copy into an audio output.</summary>
    public int? CoverStream { get; init; }
    /// <summary>Set for one remux or stream export.</summary>
    public RemuxPlan? Remux { get; init; }
    /// <summary>Set for one subtitle burn-in attempt.</summary>
    public BurnPlan? Burn { get; init; }
    public override string ToString() => Name;
}

public sealed record EngineCapabilities(IReadOnlySet<string> Encoders, IReadOnlySet<string> Muxers)
{
    /// <summary>Hardware encoders that actually initialised, not merely ones FFmpeg lists.</summary>
    public IReadOnlySet<string> Hardware { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Filters { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Decoders { get; init; } = new HashSet<string>();
}

public sealed record SourceProbe(bool HasVideo, bool HasAudio, double? VideoSeconds, double? AudioSeconds, double? Seconds, string Summary, bool HasCover = false)
{
    /// <summary>Every stream, including subtitles, cover art and attachments.</summary>
    public IReadOnlyList<MediaStreamInfo> Streams { get; init; } = Array.Empty<MediaStreamInfo>();
    public int ChapterCount { get; init; }
    public IReadOnlyList<MediaChapter> Chapters { get; init; } = Array.Empty<MediaChapter>();
    /// <summary>The container's first timestamp; MPEG-TS rarely starts at zero.</summary>
    public double StartSeconds { get; init; }
    public bool IsTransportStream { get; init; }
    public bool IsMatroska { get; init; }

    /// <summary>
    /// Matroska and WebM report the last timestamp as the duration. When the file starts late,
    /// the playing time is that minus the start, and an encoder's output is only that long.
    /// </summary>
    public double? Played(double? reported) => IsMatroska && StartSeconds > 0 && reported > StartSeconds ? reported - StartSeconds : reported;
    public IReadOnlyList<AudioTrackInfo> AudioTracks { get; init; } = Array.Empty<AudioTrackInfo>();
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();
    public int? CoverIndex { get; init; }
    public string? CoverCodec { get; init; }

    /// <summary>How long the output of a preset should be, or null when the source does not say.</summary>
    public double? Expected(ConversionPreset p)
    {
        double? v = p.Video && HasVideo ? VideoSeconds : null, a = p.Audio && HasAudio ? AudioSeconds : null;
        double? best = v is null ? a : a is null ? v : Math.Max(v.Value, a.Value);
        return Played(best ?? Seconds);
    }
}

public sealed record ConversionProgress(ConversionState State, double? Percent = null, double ProcessedSeconds = 0, double? Speed = null, TimeSpan? Eta = null);
public sealed record ConversionRequest(string Source, string Output, ConversionPreset Preset, bool Overwrite = false)
{
    /// <summary>Null means the preset's own fixed arguments, as before profiles existed.</summary>
    public EncodingSelection? Encoding { get; init; }
    /// <summary>Null for every conversion that is not an audio track extraction.</summary>
    public AudioExportSettings? Audio { get; init; }
    /// <summary>Set only for remux / stream export jobs.</summary>
    public RemuxSettings? Remux { get; init; }
    /// <summary>Set only for subtitle burn-in jobs.</summary>
    public BurnSettings? Burn { get; init; }
}
public sealed record ConversionResult(ConversionState State, string Message);
public sealed record EngineResult(bool Success, string Error);

public interface IConversionEngine
{
    Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct);
    /// <summary>Null when the file cannot be read as media.</summary>
    Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct);
    /// <summary>The last keyframe of a video stream at or before a time, or null when it cannot be found.</summary>
    Task<Keyframe?> KeyframeBeforeAsync(string path, SourceProbe source, int stream, double seconds, CancellationToken ct) => Task.FromResult<Keyframe?>(null);
    /// <summary>Sorted times of the video frames with from &lt;= time &lt; to, in seconds from the start of the file. Empty when unknown.</summary>
    Task<IReadOnlyList<double>> FrameTimesAsync(string path, SourceProbe source, int stream, double from, double to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<double>>(Array.Empty<double>());
    /// <summary>The exact bytes of an embedded picture, or null when they cannot be read.</summary>
    Task<byte[]?> PictureAsync(string path, int stream, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    /// <summary>Whether an image decodes completely.</summary>
    Task<bool> DecodesAsync(string image, bool png, CancellationToken ct) => Task.FromResult(true);
    /// <summary>Writes to <paramref name="tempOutput"/>. Cancellation must stop the encoder before the task ends.</summary>
    Task<EngineResult> RunAsync(string source, string tempOutput, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct);
}

public static class ConversionPresets
{
    private static readonly string[] H264 = { "-c:v", "libx264", "-preset", "medium", "-crf", "20", "-pix_fmt", "yuv420p", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2" };

    private static ConversionPreset VideoPreset(string id, string name, string ext, string muxer, params string[] extra) =>
        new(id, name, ext, muxer, true, true, new[] { "libx264", "aac" },
            H264.Concat(new[] { "-c:a", "aac", "-b:a", "192k" }).Concat(extra).ToArray());

    private static ConversionPreset AudioPreset(string id, string name, string ext, string muxer, string encoder, params string[] extra) =>
        new(id, name, ext, muxer, false, true, new[] { encoder }, new[] { "-c:a", encoder }.Concat(extra).ToArray());

    public static readonly IReadOnlyList<ConversionPreset> All = new[]
    {
        VideoPreset("mp4", "MP4 (H.264 + AAC)", ".mp4", "mp4", "-movflags", "+faststart"),
        VideoPreset("mkv", "MKV (H.264 + AAC)", ".mkv", "matroska"),
        new ConversionPreset("mkv-copy", "MKV (no re-encode, video and audio only)", ".mkv", "matroska", true, true, Array.Empty<string>(), new[] { "-c", "copy" }),
        AudioPreset("mp3", "MP3 audio (192 kbps)", ".mp3", "mp3", "libmp3lame", "-b:a", "192k"),
        AudioPreset("m4a", "M4A audio (AAC 192 kbps)", ".m4a", "ipod", "aac", "-b:a", "192k"),
        AudioPreset("wav", "WAV audio (16-bit PCM)", ".wav", "wav", "pcm_s16le", "-rf64", "auto"),
        AudioPreset("flac", "FLAC audio (lossless)", ".flac", "flac", "flac"),
        AudioPreset("opus", "Opus audio (128 kbps)", ".opus", "opus", "libopus", "-b:a", "128k"),
        AudioPreset("ogg", "OGG Vorbis audio (192 kbps)", ".ogg", "ogg", "libvorbis", "-b:a", "192k"),
        AudioPreset("aac", "AAC audio (ADTS, 192 kbps)", ".aac", "adts", "aac", "-b:a", "192k"),
        new ConversionPreset("audio-mp4", "MP4 video from audio (cover art or black screen)", ".mp4", "mp4", true, true, new[] { "libx264", "aac" },
            new[] { "-c:v", "libx264", "-tune", "stillimage", "-preset", "veryfast", "-crf", "23", "-g", "8", "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart" }) { FromAudio = true },
    };

    /// <summary>Only presets whose encoders and container the installed engine really has.</summary>
    public static IReadOnlyList<ConversionPreset> Available(EngineCapabilities c) =>
        All.Where(p => c.Muxers.Contains(p.Muxer) && p.Encoders.All(c.Encoders.Contains)).ToList();

    public static bool Fits(ConversionPreset p, SourceProbe s) => p.FromAudio ? s.HasAudio && !s.HasVideo : p.Video ? s.HasVideo : s.HasAudio;

    /// <summary>The reason a source does not suit a preset.</summary>
    public static string WhyNot(ConversionPreset p, SourceProbe s) =>
        p.FromAudio ? (s.HasVideo ? "Already has video; use a normal video format." : "Has no audio track.")
        : p.Video ? "The source has no video track." : "The source has no audio track.";
}

public static class ConversionStates
{
    public static bool IsBusy(ConversionState s) => s is ConversionState.Preparing or ConversionState.Converting or ConversionState.Validating;

    public static bool CanMove(ConversionState from, ConversionState to) => from switch
    {
        ConversionState.Preparing => to is ConversionState.Converting or ConversionState.Failed or ConversionState.Cancelled,
        ConversionState.Converting => to is ConversionState.Validating or ConversionState.Failed or ConversionState.Cancelled,
        ConversionState.Validating => to is ConversionState.Completed or ConversionState.Failed or ConversionState.Cancelled,
        _ => to is ConversionState.Preparing,     // idle or finished: only a new job can start
    };
}

public static class ConversionRules
{
    /// <summary>Null when the request is acceptable, otherwise the reason it is not.</summary>
    public static string? Validate(ConversionRequest r)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(r.Source) || !File.Exists(r.Source)) return "The source file was not found.";
            if (string.IsNullOrWhiteSpace(r.Output) || !Path.IsPathFullyQualified(r.Output)) return "Choose an output folder and file name.";
            var name = Path.GetFileName(r.Output);
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*' }) >= 0
                || Path.GetFileNameWithoutExtension(name).Trim(' ', '.').Length == 0) return "The output file name is not valid.";
            if (!string.Equals(Path.GetExtension(r.Output), r.Preset.Extension, StringComparison.OrdinalIgnoreCase))
                return $"The output file must end in {r.Preset.Extension}.";
            if (r.Encoding != null && EncodingRules.Validate(r.Encoding.Settings) is { } bad) return bad;
            if (r.Audio != null && AudioRules.Validate(r.Audio, r.Preset) is { } badAudio) return badAudio;
            if (RemuxRules.IsContainer(r.Preset) != (r.Remux != null)) return "The remux settings are missing or do not suit this format.";
            if (r.Remux != null && (r.Audio != null || (r.Encoding != null && !r.Remux.FrameAccurate))) return "A remux cannot also re-encode.";
            if (r.Remux is { FrameAccurate: true } exact && ExactClipRules.Validate(exact, r.Encoding) is { } badExact) return badExact;
            if (r.Remux != null && RemuxRules.Validate(r.Remux, r.Preset) is { } badRemux) return badRemux;
            if (BurnRules.IsBurnPreset(r.Preset) != (r.Burn != null)) return "The subtitle burn settings are missing or do not suit this format.";
            if (r.Burn != null && (r.Encoding == null || r.Remux != null || r.Audio != null)) return "Burning subtitles needs encoding settings.";
            if (r.Burn != null && BurnRules.Validate(r.Burn) is { } badBurn) return badBurn;
            if (r.Burn?.External is { } subs && SameFile(subs.Path, r.Output)) return "The output cannot be the subtitle file.";
            if (SameFile(r.Source, r.Output)) return "The output cannot be the source file.";
            if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(r.Output)))) return "The output folder does not exist.";
            if (Directory.Exists(r.Output)) return "The output name is an existing folder.";
            if (!r.Overwrite && File.Exists(r.Output)) return "A file with that name already exists.";
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return "The path is not valid: " + ex.Message;
        }
    }

    public static bool SameFile(string a, string b)
    {
        static string Real(string p)
        {
            var full = Path.GetFullPath(p);
            return File.Exists(full) ? new FileInfo(full).ResolveLinkTarget(true)?.FullName ?? full : full;
        }
        // Case-insensitive on purpose: VEXORA is Windows-only, and refusing too much is the safe side.
        return string.Equals(Real(a), Real(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A generous minimum of free space; the real size is unknown until encoding finishes.</summary>
    public static long RequiredBytes(long sourceBytes, double? seconds, ConversionPreset p)
    {
        const long floor = 50L * 1024 * 1024;
        if (p.IsCopy) return sourceBytes + floor;
        if (seconds is not { } s) return floor;
        double perSecond = p.Id == "wav" ? 200_000 : p.FromAudio ? 40_000 : p.Video ? 250_000 : p.Id == "flac" ? 120_000 : 25_000;
        return (long)(s * perSecond) + floor;
    }

    public static string TempPath(string output) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, $".vexora-{Guid.NewGuid():N}.vxpart");

    /// <summary>Percent and ETA only from real measurements; null when they cannot be known.</summary>
    public static ConversionProgress Progress(double processed, double? speed, double? expected)
    {
        if (expected is not > 0) return new(ConversionState.Converting, null, processed, speed);
        double percent = Math.Clamp(processed / expected.Value * 100, 0, 99);   // 100 is reserved for a validated file
        TimeSpan? eta = speed is > 0.01 ? TimeSpan.FromSeconds(Math.Max(0, expected.Value - processed) / speed.Value) : null;
        return new(ConversionState.Converting, percent, processed, speed, eta);
    }

    /// <summary>Reads one "key=value" line of FFmpeg's -progress output.</summary>
    public static void ReadProgressLine(string line, ref double processed, ref double? speed, out bool blockEnd)
    {
        blockEnd = false;
        int i = line.IndexOf('=');
        if (i < 0) return;
        string key = line[..i], value = line[(i + 1)..].Trim();
        if (key == "out_time_us" && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0) processed = us / 1e6;
        else if (key == "speed") speed = double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : null;
        else if (key == "progress") blockEnd = true;
    }
}

/// <summary>One conversion: validate, encode to a temporary file, check it, then move it into place. The source is only read.</summary>
public sealed class ConversionService
{
    private readonly IConversionEngine _engine;
    private readonly Func<string, long?> _freeBytes;

    public ConversionService(IConversionEngine engine, Func<string, long?>? freeBytes = null)
    {
        _engine = engine;
        _freeBytes = freeBytes ?? FreeBytes;
    }

    public async Task<ConversionResult> ConvertAsync(ConversionRequest r, IProgress<ConversionProgress>? progress, CancellationToken ct)
    {
        var state = ConversionState.Idle;
        var gate = new object();
        void Move(ConversionState next)
        {
            lock (gate)
            {
                if (!ConversionStates.CanMove(state, next)) throw new InvalidOperationException($"{state} -> {next}");
                state = next;
            }
            progress?.Report(new ConversionProgress(next, next == ConversionState.Completed ? 100 : null));
        }
        ConversionResult End(ConversionState s, string message) { Move(s); return new(s, message); }

        string? temp = null;

        // Frame-accurate clips. Never falls back to stream copy.
        async Task<ConversionResult> ExactAsync(ClipRange range, RemuxPlan plan)
        {
            var source = (await _engine.ProbeAsync(r.Source, ct).ConfigureAwait(false))!;
            var settings = r.Encoding!.Settings;
            var audio = r.Remux!.AudioCodec;
            var caps = await _engine.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            if (ExactClipRules.WhyUnavailable(r.Preset, plan.Streams.Select(s => s.Type), settings, audio, caps) is { } why)
                return End(ConversionState.Failed, why);
            var picture = plan.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            Keyframe? key = null;
            if (picture != null && source.IsTransportStream)
            {
                key = await _engine.KeyframeBeforeAsync(r.Source, source, picture.Index, range.Start, ct).ConfigureAwait(false);
                if (key == null) return End(ConversionState.Failed, "No keyframe was found before the start, so an accurate cut is not possible.");
            }
            plan = plan with { Clip = ExactClipRules.Plan(range, key, source.IsTransportStream) };
            var encoders = picture == null ? new string?[] { null } : Encoders.Candidates(settings, caps).ToArray();

            temp = ConversionRules.TempPath(r.Output);
            Move(ConversionState.Converting);
            EngineResult run = new(false, "");
            int tried = 0;
            foreach (var encoder in encoders)
            {
                tried++;
                plan = plan with { Exact = new(encoder, settings, audio) };
                run = await _engine.RunAsync(r.Source, temp, r.Preset with { Remux = plan },
                    (at, speed) => progress?.Report(ConversionRules.Progress(at, speed, range.End - range.Start)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (run.Success) break;
                Delete(temp);
            }
            if (!run.Success) return End(ConversionState.Failed, "Frame-accurate extraction failed. " + run.Error);

            Move(ConversionState.Validating);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0) return End(ConversionState.Failed, "FFmpeg produced no output.");
            var made = await _engine.ProbeAsync(temp, ct).ConfigureAwait(false);
            if (made == null) return End(ConversionState.Failed, "The output cannot be read.");
            var (wrong, remarks) = RemuxRules.Verify(r.Preset, plan, source, made);
            if (wrong != null) return End(ConversionState.Failed, wrong);

            var notes = remarks.ToList();
            if (picture != null)
            {
                var written = made.Streams.First(s => s.Type == MediaStreamType.Video);
                int got = (await _engine.FrameTimesAsync(temp, made, written.Index, 0, double.MaxValue, ct).ConfigureAwait(false)).Count;
                int want = settings.Fps > 0 ? (int)Math.Round((range.End - range.Start) * settings.Fps)
                    : (await _engine.FrameTimesAsync(r.Source, source, picture.Index, range.Start, range.End, ct).ConfigureAwait(false)).Count;
                if (got > 0 && want > 0)
                {
                    // One frame of slack for timestamp rounding; two when the frame rate is converted.
                    if (Math.Abs(got - want) > (settings.Fps > 0 ? 2 : 1))
                        return End(ConversionState.Failed, $"The clip has {got} frames instead of {want}, so its boundaries are wrong.");
                    notes.Add($"{got} video frames (expected {want}).");
                }
                else notes.Add("Frame boundaries could not be verified for this source.");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, r.Output, r.Overwrite);
            temp = null;
            var how = encoders[tried - 1] is { } used ? $" with {used}" : "";
            var fallback = tried > 1 ? " An earlier hardware attempt failed, so this is the fallback." : "";
            return End(ConversionState.Completed, string.Join(" ", notes.Prepend($"Frame-accurate clip re-encoded{how}.{fallback}")));
        }
        // Byte for byte: the kept pictures and the new one, nothing else.
        async Task<bool> PicturesMatchAsync(int? replaced, string? added, SourceProbe before, string output, SourceProbe after)
        {
            async Task<string?> HashOf(string path, int stream) =>
                await _engine.PictureAsync(path, stream, ct).ConfigureAwait(false) is { } data ? ArtworkRules.Hash(data) : null;
            var want = new List<string?>();
            foreach (var p in ArtworkRules.Pictures(before).Where(p => p.Index != replaced)) want.Add(await HashOf(r.Source, p.Index).ConfigureAwait(false));
            if (added != null) want.Add(added);
            var got = new List<string?>();
            foreach (var p in ArtworkRules.Pictures(after)) got.Add(await HashOf(output, p.Index).ConfigureAwait(false));
            return !want.Contains(null) && want.Order().SequenceEqual(got.Order());
        }
        // Every kept track must still have all its entries, and the new one all of the file's.
        async Task<bool> CuesMatchAsync(RemuxPlan plan, SourceProbe before, string output, SourceProbe after)
        {
            async Task<int> Count(string path, SourceProbe probe, int stream) =>
                (await _engine.FrameTimesAsync(path, probe, stream, 0, double.MaxValue, ct).ConfigureAwait(false)).Count;
            var want = plan.Streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
            var got = after.Streams.Where(s => s.Type == MediaStreamType.Subtitle).OrderBy(s => s.Index).ToList();
            if (want.Count != got.Count) return false;
            for (int i = 0; i < want.Count; i++)
            {
                int expected;
                if (want[i].Index != SubtitleRules.NewIndex) expected = await Count(r.Source, before, want[i].Index).ConfigureAwait(false);
                else
                {
                    var file = plan.Subtitles!.Edit.Add!.Path;
                    var probe = await _engine.ProbeAsync(file, ct).ConfigureAwait(false);
                    if (probe == null) return false;
                    expected = await Count(file, probe, probe.Streams[0].Index).ConfigureAwait(false);
                    if (expected == 0) return false;
                }
                if (await Count(output, after, got[i].Index).ConfigureAwait(false) != expected) return false;
            }
            return true;
        }
        // Burn-in: check everything again, encode (hardware first if asked), verify, then move into place.
        async Task<ConversionResult> BurnAsync(SourceProbe source)
        {
            var b = r.Burn!;
            var settings = r.Encoding!.Settings;
            var caps = await _engine.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            if (Encoders.WhyUnavailable(r.Preset, settings, caps) is { } why) return End(ConversionState.Failed, why);
            if (BurnRules.WhyNot(b.Codec, caps) is { } cannot) return End(ConversionState.Failed, cannot);
            if (BurnRules.Picture(source) is not { Width: > 0, Height: > 0 }) return End(ConversionState.Failed, "The source has no video track.");
            if (new FileInfo(r.Source).Length != b.SourceSize) return End(ConversionState.Failed, "The video changed since it was chosen. Add it again.");
            double externalStart = 0;
            var subtitles = source;
            if (b.External is { } file)
            {
                if ((BurnRules.Changed(file) ?? BurnRules.Changed(b.Companion)) is { } stale) return End(ConversionState.Failed, stale);
                var probed = await _engine.ProbeAsync(file.Path, ct).ConfigureAwait(false);
                if (probed == null) return End(ConversionState.Failed, "The subtitle file is invalid or unsupported.");
                subtitles = probed;
                externalStart = probed.StartSeconds;
            }
            if (!subtitles.Streams.Any(s => s.Index == b.Stream && s.Type == MediaStreamType.Subtitle && s.Codec == b.Codec && (b.External != null || s.Language == b.Language)))
                return End(ConversionState.Failed, "The chosen subtitle track is no longer there. Add the job again.");

            var folder = Path.GetDirectoryName(Path.GetFullPath(r.Output))!;
            long need = ConversionRules.RequiredBytes(new FileInfo(r.Source).Length, BurnRules.Length(source), r.Preset);
            if (_freeBytes(folder) is { } free && free < need)
                return End(ConversionState.Failed, $"Not enough disk space: about {need / 1048576:N0} MB needed, {free / 1048576:N0} MB free.");

            temp = ConversionRules.TempPath(r.Output);
            Move(ConversionState.Converting);
            EngineResult run = new(false, "");
            double? length = BurnRules.Length(source);
            BurnPlan? plan = null;
            int tried = 0;
            foreach (var encoder in Encoders.Candidates(settings, caps))
            {
                tried++;
                plan = new(b, source, settings, encoder, externalStart);
                run = await _engine.RunAsync(r.Source, temp, r.Preset with { Burn = plan },
                    (done, speed) => progress?.Report(ConversionRules.Progress(done, speed, length)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (run.Success) break;
                Delete(temp);
            }
            if (!run.Success) return End(ConversionState.Failed, "Burning subtitles failed. " + run.Error);

            Move(ConversionState.Validating);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0) return End(ConversionState.Failed, "The encoder produced no output.");
            var made = await _engine.ProbeAsync(temp, ct).ConfigureAwait(false);
            int Count(SourceProbe s, MediaStreamType type) => s.Streams.Count(x => x.Type == type);
            var kept = BurnRules.Kept(plan!, r.Preset.Muxer);
            if (made == null || !made.HasVideo || Count(made, MediaStreamType.Audio) != Count(source, MediaStreamType.Audio)
                || Count(made, MediaStreamType.Subtitle) != kept.Count)
                return End(ConversionState.Failed, "The output is missing tracks or cannot be read.");
            if (length is > 0 && BurnRules.Length(made) is { } got && got < length - Math.Max(2, length.Value * 0.02))
                return End(ConversionState.Failed, $"The output is incomplete ({got:0}s of {length:0}s). The source may be damaged.");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, r.Output, r.Overwrite);
            temp = null;
            int lost = Count(source, MediaStreamType.Subtitle) - kept.Count - (b.External == null && !b.KeepTrack ? 1 : 0);
            return End(ConversionState.Completed, $"Subtitles burned in with {plan!.Encoder}."
                + (tried > 1 ? " An earlier hardware attempt failed, so this is the fallback." : "")
                + (lost > 0 ? $" {lost} other subtitle track(s) could not be kept in {r.Preset.Extension}." : ""));
        }
        Move(ConversionState.Preparing);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (ConversionRules.Validate(r) is { } problem) return End(ConversionState.Failed, problem);

            var source = await _engine.ProbeAsync(r.Source, ct).ConfigureAwait(false);
            if (source == null) return End(ConversionState.Failed, "The source file could not be read as media.");
            if (r.Burn != null) return await BurnAsync(source).ConfigureAwait(false);
            if (r.Remux is { } remux)
            {
                var (plan, why) = RemuxRules.Plan(r.Preset, remux, source, r.Encoding);
                if (plan == null) return End(ConversionState.Failed, why!);
                var target = Path.GetDirectoryName(Path.GetFullPath(r.Output))!;
                long bytes = ConversionRules.RequiredBytes(new FileInfo(r.Source).Length, source.Seconds, r.Preset);
                // A clip needs only its share of the file, with a generous margin for the keyframe lead-in.
                if (remux.Clip is { } part && source.Seconds is > 0)
                    bytes = (long)(new FileInfo(r.Source).Length * Math.Clamp((part.End - part.Start + 30) / source.Seconds.Value, 0, 1)) + 50L * 1024 * 1024;
                // A re-encode's size follows its settings, not the source.
                if (remux is { FrameAccurate: true, Clip: { } wanted }) bytes = (long)((wanted.End - wanted.Start) * 250_000) + 50L * 1024 * 1024;
                if (_freeBytes(target) is { } space && space < bytes)
                    return End(ConversionState.Failed, $"Not enough disk space: about {bytes / 1048576:N0} MB needed, {space / 1048576:N0} MB free.");
                if (remux.Clip is { } range)
                {
                    if (ClipRules.Validate(range, source.Seconds) is { } badRange) return End(ConversionState.Failed, badRange);
                    if (remux.FrameAccurate)
                        return await ExactAsync(range, plan).ConfigureAwait(false);
                    Keyframe? key = null;
                    if (plan.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video) is { } picture)
                    {
                        key = await _engine.KeyframeBeforeAsync(r.Source, source, picture.Index, range.Start, ct).ConfigureAwait(false);
                        if (key == null) return End(ConversionState.Failed, "No keyframe was found before the start, so a reliable copy is not possible.");
                    }
                    plan = plan with { Clip = ClipRules.Plan(range, key, source.IsTransportStream) };
                }
                if (plan.Art?.Edit is { Image: { } picked } change)
                {
                    var (image, bad) = ArtworkRules.ReadImage(picked);
                    if (image == null) return End(ConversionState.Failed, bad!);
                    if (image.Sha256 != change.ImageSha256 || image.Png != change.Png)
                        return End(ConversionState.Failed, "The image changed since it was chosen. Choose it again.");
                    if (!await _engine.DecodesAsync(picked, image.Png, ct).ConfigureAwait(false))
                        return End(ConversionState.Failed, "The image is damaged and cannot be decoded.");
                }
                if (plan.Subtitles?.Edit.Add is { } extra && SubtitleRules.Changed(extra) is { } stale)
                    return End(ConversionState.Failed, stale);
                temp = ConversionRules.TempPath(r.Output);
                var length = plan.Clip is { } cut ? cut.Seek + cut.Length - cut.ActualStart : RemuxRules.Expected(plan, source);
                Move(ConversionState.Converting);
                var copy = await _engine.RunAsync(r.Source, temp, r.Preset with { Remux = plan },
                    (at, speed) => progress?.Report(ConversionRules.Progress(at, speed, length)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!copy.Success) return End(ConversionState.Failed, (plan.Subtitles != null ? "Saving subtitle tracks failed. " : plan.Chapters != null ? "Saving chapters failed. " : plan.Art != null ? "Saving artwork failed. " : plan.Edit != null ? "Saving metadata failed. " : "Remux failed. ") + copy.Error);
                Move(ConversionState.Validating);
                if (!File.Exists(temp) || new FileInfo(temp).Length == 0) return End(ConversionState.Failed, "FFmpeg produced no output.");
                var made = await _engine.ProbeAsync(temp, ct).ConfigureAwait(false);
                if (made == null) return End(ConversionState.Failed, "The output cannot be read.");
                var (wrong, remarks) = RemuxRules.Verify(r.Preset, plan, source, made);
                if (wrong != null) return End(ConversionState.Failed, wrong);
                if (plan.Art is { } art && !await PicturesMatchAsync(art.Edit.Target, art.Edit.Action == ArtworkAction.Remove ? null : art.Edit.ImageSha256, source, temp, made).ConfigureAwait(false))
                    return End(ConversionState.Failed, "The artwork in the output is not what was expected.");
                if (plan.Subtitles != null)
                {
                    if (!await PicturesMatchAsync(null, null, source, temp, made).ConfigureAwait(false))
                        return End(ConversionState.Failed, "The cover art in the output is not what was expected.");
                    if (!await CuesMatchAsync(plan, source, temp, made).ConfigureAwait(false))
                        return End(ConversionState.Failed, "A subtitle track in the output is incomplete.");
                }
                if (plan.Chapters != null && !await PicturesMatchAsync(null, null, source, temp, made).ConfigureAwait(false))
                    return End(ConversionState.Failed, "The cover art in the output is not what was expected.");
                ct.ThrowIfCancellationRequested();
                File.Move(temp, r.Output, r.Overwrite);
                temp = null;
                if (plan.Subtitles != null) return End(ConversionState.Completed, "Subtitle tracks saved and verified (no re-encoding).");
                if (plan.Chapters != null) return End(ConversionState.Completed, string.Join(" ", remarks.Prepend("Chapters saved and verified (no re-encoding).")));
                if (plan.Art != null) return End(ConversionState.Completed, string.Join(" ", remarks.Prepend("Artwork saved and verified (no re-encoding).")));
                return End(ConversionState.Completed, string.Join(" ", remarks.Prepend(plan.Edit != null ? "Metadata saved and verified (no re-encoding)." : "Stream copy completed (no re-encoding).")));
            }
            if (!ConversionPresets.Fits(r.Preset, source))
                return End(ConversionState.Failed, ConversionPresets.WhyNot(r.Preset, source));

            AudioTrackInfo? track = null;
            if (r.Audio?.Track is { } pick)
            {
                track = source.AudioTracks.FirstOrDefault(t => t.Index == pick.Index);
                if (track == null || !pick.Matches(track))
                    return End(ConversionState.Failed, "The chosen audio track is no longer there. The file changed; add it again.");
            }

            // One attempt normally; with "prefer hardware", each working encoder and then software.
            var attempts = new List<(ConversionPreset Preset, string? Encoder)>();
            if (r.Encoding is { } chosen && EncodingRules.Applies(r.Preset))
            {
                var caps = await _engine.GetCapabilitiesAsync(ct).ConfigureAwait(false);
                if (Encoders.WhyUnavailable(r.Preset, chosen.Settings, caps) is { } why) return End(ConversionState.Failed, why);
                if (EncodingRules.VideoApplies(r.Preset))
                    foreach (var e in Encoders.Candidates(chosen.Settings, caps)) attempts.Add((EncodingArguments.Apply(r.Preset, chosen.Settings, e), e));
                else attempts.Add((EncodingArguments.Apply(r.Preset, chosen.Settings, null), null));
            }
            else attempts.Add((r.Preset, null));

            var notes = new List<string>();
            // New formats are fitted to the source even from Convert / Save; older ones are left exactly as before.
            if (r.Audio != null || r.Preset.Id is "opus" or "ogg" or "aac")
            {
                var plan = AudioRules.Plan(attempts[0].Preset, r.Audio, track ?? source.AudioTracks.FirstOrDefault(), source,
                    strict: r.Audio != null && r.Encoding != null);
                if (plan.Error != null) return End(ConversionState.Failed, plan.Error);
                attempts[0] = (plan.Preset, attempts[0].Encoder);
                notes.AddRange(plan.Notes);
            }

            var folder = Path.GetDirectoryName(Path.GetFullPath(r.Output))!;
            long need = ConversionRules.RequiredBytes(new FileInfo(r.Source).Length, source.Played(track?.Seconds) ?? source.Expected(r.Preset), r.Preset);
            if (_freeBytes(folder) is { } free && free < need)
                return End(ConversionState.Failed, $"Not enough disk space: about {need / 1048576:N0} MB needed, {free / 1048576:N0} MB free.");

            temp = ConversionRules.TempPath(r.Output);
            double? expected = track == null ? source.Expected(r.Preset) : source.Played(track.Seconds ?? source.Seconds);
            Move(ConversionState.Converting);
            EngineResult run = new(false, "");
            string? used = null;
            int tried = 0;
            foreach (var (preset, encoder) in attempts)
            {
                tried++;
                used = encoder;
                run = await _engine.RunAsync(r.Source, temp, preset,
                    (done, speed) => progress?.Report(ConversionRules.Progress(done, speed, expected)), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (run.Success) break;
                Delete(temp);
            }
            if (!run.Success) return End(ConversionState.Failed, "Conversion failed. " + run.Error);

            Move(ConversionState.Validating);
            if (!File.Exists(temp) || new FileInfo(temp).Length == 0) return End(ConversionState.Failed, "The encoder produced no output.");
            var result = await _engine.ProbeAsync(temp, ct).ConfigureAwait(false);
            if (result == null || (r.Preset.Video && !result.HasVideo) || (r.Preset.Audio && source.HasAudio && !result.HasAudio))
                return End(ConversionState.Failed, "The output is missing tracks or cannot be read.");
            // A track without its own length cannot be judged against the whole file's.
            if ((track == null || track.Seconds != null) && expected is > 0 && result.Played(result.Seconds) is { } got && got < expected - Math.Max(2, expected.Value * 0.02))
                return End(ConversionState.Failed, $"The output is incomplete ({got:0}s of {expected:0}s). The source may be damaged.");

            if (track != null)
            {
                if (r.Audio!.KeepMetadata && AudioRules.MissingTags(source, track, result) is { Count: > 0 } lost)
                    notes.Add("Metadata not kept: " + string.Join(", ", lost) + ".");
                if (attempts[0].Preset.CoverStream != null && !result.HasCover) notes.Add("Cover art was not kept.");
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temp, r.Output, r.Overwrite);   // without Overwrite this throws if a file appeared meanwhile
            temp = null;
            var done = used == null ? "Conversion completed."
                : $"Conversion completed with {used}." + (tried > 1 ? " An earlier hardware attempt failed, so this is the fallback." : "");
            return End(ConversionState.Completed, string.Join(" ", notes.Prepend(done)));
        }
        catch (OperationCanceledException) { return End(ConversionState.Cancelled, "Conversion cancelled."); }
        catch (Exception ex) { return End(ConversionState.Failed, "Conversion failed. " + ex.Message); }
        finally { if (temp != null) Delete(temp); }
    }

    private static void Delete(string path)
    {
        // Only ever our own .vxpart file. Antivirus can hold it for a moment, so try a few times.
        for (int i = 0; i < 5; i++)
        {
            try { File.Delete(path); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    private static long? FreeBytes(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace; }
        catch { return null; }    // e.g. a network share: the encoder reports a full disk itself
    }
}
