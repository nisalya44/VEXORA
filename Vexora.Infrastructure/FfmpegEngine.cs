using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Runs a user-installed FFmpeg as a separate process. Nothing from FFmpeg is linked into or shipped with VEXORA.</summary>
public sealed partial class FfmpegEngine : IConversionEngine
{
    private readonly string _ffmpeg, _ffprobe;
    private FfmpegEngine(string ffmpeg, string ffprobe) { _ffmpeg = ffmpeg; _ffprobe = ffprobe; }
    public string Location => _ffmpeg;

    private static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>Looks in the given folders, then on PATH. ffmpeg and ffprobe must sit side by side.</summary>
    public static FfmpegEngine? Find(IEnumerable<string?> preferredFolders, bool searchPath = true)
    {
        var folders = preferredFolders.ToList();
        if (searchPath) folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f) || !Path.IsPathFullyQualified(f)) continue;   // never the current directory
            string a = Path.Combine(f, Exe("ffmpeg")), b = Path.Combine(f, Exe("ffprobe"));
            if (File.Exists(a) && File.Exists(b)) return new FfmpegEngine(a, b);
        }
        return null;
    }

    public async Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        var encoders = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-encoders" }, null, ct).ConfigureAwait(false);
        var muxers = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-muxers" }, null, ct).ConfigureAwait(false);
        if (encoders.Code != 0 || muxers.Code != 0) throw new InvalidOperationException("FFmpeg did not run correctly.");
        static HashSet<string> Names(string text) => text.Split('\n')
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length > 1).Select(p => p[1]).ToHashSet();
        var names = Names(encoders.Out);
        var working = new HashSet<string>();
        foreach (var e in Encoders.Hardware.Where(names.Contains))
            if (await InitialisesAsync(e, ct).ConfigureAwait(false)) working.Add(e);
        var filters = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-filters" }, null, ct).ConfigureAwait(false);
        var decoders = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-decoders" }, null, ct).ConfigureAwait(false);
        return new(names, Names(muxers.Out)) { Hardware = working, Filters = Names(filters.Out), Decoders = Names(decoders.Out) };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Tested = new();

    /// <summary>Encodes a few black frames. Cached until VEXORA restarts or FFmpeg is replaced.</summary>
    private async Task<bool> InitialisesAsync(string encoder, CancellationToken ct)
    {
        var key = $"{_ffmpeg}|{File.GetLastWriteTimeUtc(_ffmpeg).Ticks}|{encoder}";
        if (Tested.TryGetValue(key, out var known)) return known;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        bool ok;
        try
        {
            ok = (await RunAsync(_ffmpeg, new[] { "-hide_banner", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30",
                "-frames:v", "5", "-c:v", encoder, "-pix_fmt", encoder.EndsWith("_qsv") ? "nv12" : "yuv420p", "-f", "null", "-" }, null, limit.Token).ConfigureAwait(false)).Code == 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ok = false; }
        return Tested[key] = ok;
    }

    public async Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct)
    {
        var r = await RunAsync(_ffprobe, new[] { "-v", "error", "-protocol_whitelist", "file", "-show_format", "-show_streams", "-show_chapters", "-of", "json", "file:" + path }, null, ct).ConfigureAwait(false);
        if (r.Code != 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(r.Out);
            static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            static double? Seconds(JsonElement e) => double.TryParse(Text(e, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : null;

            static double Start(JsonElement root) => root.TryGetProperty("format", out var x)
                && double.TryParse(Text(x, "start_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var at) ? at : 0;
            static List<MediaChapter> Chapters(JsonElement root)
            {
                var list = new List<MediaChapter>();
                if (!root.TryGetProperty("chapters", out var array)) return list;
                foreach (var c in array.EnumerateArray())
                {
                    var tb = (Text(c, "time_base") ?? "").Split('/');
                    long? At(string name) => tb.Length == 2 && long.TryParse(tb[0], out var num) && long.TryParse(tb[1], out var den) && den > 0
                        && c.TryGetProperty(name, out var v) && v.TryGetInt64(out var at) ? ChapterEditRules.ToNs(at, num, den) : null;
                    var title = c.TryGetProperty("tags", out var t) ? t.EnumerateObject()
                        .FirstOrDefault(x => x.Name.Equals("title", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } p ? p.Value.GetString() : null : null;
                    // Unreadable times stay in the list as an invalid chapter, so it is reported instead of dropped.
                    list.Add(new(At("start") ?? -1, At("end") ?? -1, title ?? ""));
                }
                return list;
            }
            bool video = false, audio = false, cover = false; double? vs = null, asec = null;
            var parts = new List<string>();
            var tracks = new List<AudioTrackInfo>();
            int? coverIndex = null; string? coverCodec = null;
            static Dictionary<string, string> Tags(JsonElement e)
            {
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (e.TryGetProperty("tags", out var t))
                    foreach (var p in t.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String) d[p.Name] = p.Value.GetString()!;
                return d;
            }
            static MediaStreamInfo Stream(JsonElement s, int index, string? type)
            {
                var tags = Tags(s);
                var set = s.TryGetProperty("disposition", out var d)
                    ? d.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() == 1).Select(p => p.Name).ToList()
                    : new List<string>();
                // FFmpeg 9 also marks cover art in an MP4 with chapters as timed_thumbnails. Written back,
                // that flag turns the cover into an ordinary video stream.
                if (set.Contains("attached_pic")) set.Remove("timed_thumbnails");
                var kind = set.Contains("attached_pic") && type == "video" ? MediaStreamType.AttachedPicture : type switch
                {
                    "video" => MediaStreamType.Video, "audio" => MediaStreamType.Audio, "subtitle" => MediaStreamType.Subtitle,
                    "attachment" => MediaStreamType.Attachment, _ => MediaStreamType.Data,
                };
                var language = tags.GetValueOrDefault("language");
                var rate = (Text(s, "avg_frame_rate") ?? "").Split('/');
                double? fps = rate.Length == 2 && double.TryParse(rate[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                    && double.TryParse(rate[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && n > 0 && m > 0 ? n / m : null;
                return new MediaStreamInfo(index, kind, Text(s, "codec_name") ?? "unknown")
                {
                    Profile = Text(s, "profile"),
                    StartSeconds = double.TryParse(Text(s, "start_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var first) ? first : null,
                    Language = language is null or "und" or "" ? null : language,
                    Title = tags.GetValueOrDefault("title"),
                    IsDefault = set.Contains("default"), IsForced = set.Contains("forced"), Dispositions = set, Tags = tags,
                    Seconds = Seconds(s) ?? (TimeSpan.TryParse(tags.GetValueOrDefault("DURATION")?.Split('.')[0], CultureInfo.InvariantCulture, out var span) && span > TimeSpan.Zero ? span.TotalSeconds : (double?)null),
                    Kbps = Number(s, "bit_rate") is { } bits ? (int)Math.Round(bits / 1000.0) : null,
                    Width = Number(s, "width"), Height = Number(s, "height"), FrameRate = kind == MediaStreamType.Video ? fps : null,
                    PixelFormat = Text(s, "pix_fmt"), Channels = Number(s, "channels"), ChannelLayout = Text(s, "channel_layout"), SampleRate = Number(s, "sample_rate"),
                };
            }
            static int? Number(JsonElement e, string name) => !e.TryGetProperty(name, out var v) ? null
                : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
                : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
            if (!doc.RootElement.TryGetProperty("streams", out var streams)) return null;
            var all = new List<MediaStreamInfo>();
            foreach (var s in streams.EnumerateArray())
            {
                var type = Text(s, "codec_type");
                if (Number(s, "index") is { } at) all.Add(Stream(s, at, type));
                // Cover art is stored as a video stream; it is not video.
                if (s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var pic) && pic.GetInt32() == 1)
                {
                    if (type == "video") { cover = true; coverIndex ??= Number(s, "index"); coverCodec ??= Text(s, "codec_name"); }
                    continue;
                }
                if (type == "audio" && Number(s, "index") is { } index)
                {
                    var tags = Tags(s);
                    var language = tags.GetValueOrDefault("language");
                    // Matroska stores a track's length only as a DURATION tag.
                    var length = Seconds(s) ?? (TimeSpan.TryParse(tags.GetValueOrDefault("DURATION")?.Split('.')[0], CultureInfo.InvariantCulture, out var span) && span > TimeSpan.Zero ? span.TotalSeconds : (double?)null);
                    tracks.Add(new AudioTrackInfo(index, tracks.Count + 1, Text(s, "codec_name") ?? "unknown")
                    {
                        Language = language is null or "und" or "" ? null : language,
                        Title = tags.GetValueOrDefault("title"),
                        Channels = Number(s, "channels") ?? 0,
                        ChannelLayout = Text(s, "channel_layout"),
                        SampleRate = Number(s, "sample_rate"),
                        Kbps = Number(s, "bit_rate") is { } bits ? (int)Math.Round(bits / 1000.0) : null,
                        Seconds = length,
                        IsDefault = s.TryGetProperty("disposition", out var flags) && Number(flags, "default") == 1,
                        Tags = tags,
                    });
                }
                if (type == "video" && !video)
                {
                    video = true; vs = Seconds(s);
                    var size = s.TryGetProperty("width", out var w) && s.TryGetProperty("height", out var h) ? $" {w.GetInt32()}x{h.GetInt32()}" : "";
                    parts.Add($"Video: {Text(s, "codec_name")}{size}");
                }
                else if (type == "audio" && !audio) { audio = true; asec = Seconds(s); parts.Add($"Audio: {Text(s, "codec_name")}"); }
            }
            double? total = doc.RootElement.TryGetProperty("format", out var f) ? Seconds(f) : null;
            if (!video && !audio && all.All(s => s.Type != MediaStreamType.Subtitle)) return null;
            if (cover && !video) parts.Add("Cover art");
            if (total is { } t) parts.Add(TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss"));
            var fileTags = doc.RootElement.TryGetProperty("format", out var format) ? Tags(format) : new();
            return new(video, audio, vs, asec, total, string.Join("  •  ", parts), cover && !video)
            {
                Streams = all, ChapterCount = doc.RootElement.TryGetProperty("chapters", out var chapters) ? chapters.GetArrayLength() : 0,
                Chapters = Chapters(doc.RootElement), StartSeconds = Start(doc.RootElement), IsMatroska = doc.RootElement.TryGetProperty("format", out var box) && Text(box, "format_name")?.Contains("matroska") == true, IsTransportStream = doc.RootElement.TryGetProperty("format", out var kind) && Text(kind, "format_name") == "mpegts",
                AudioTracks = tracks, Tags = fileTags, CoverIndex = coverIndex, CoverCodec = coverCodec,
            };
        }
        catch (JsonException) { return null; }
    }

    public async Task<Keyframe?> KeyframeBeforeAsync(string path, SourceProbe source, int stream, double seconds, CancellationToken ct)
    {
        double target = source.StartSeconds + seconds + 0.05;     // the first frame often sits a few ms after zero
        static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        // Look in a short window first; widen to the whole lead-up only for files with very long keyframe gaps.
        foreach (var from in new[] { Math.Max(0, target - 30), 0 })
        {
            Keyframe? best = null;
            var r = await RunAsync(_ffprobe, new[] { "-v", "error", "-protocol_whitelist", "file", "-select_streams", stream.ToString(CultureInfo.InvariantCulture),
                "-read_intervals", N(from) + "%" + N(target + 1), "-show_entries", "packet=pts_time,dts_time,flags", "-of", "compact=p=0", "file:" + path },
                line =>
                {
                    var f = line.Split('|').Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
                    if (!f.GetValueOrDefault("flags", "").StartsWith('K')
                        || !double.TryParse(f.GetValueOrDefault("pts_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pts) || pts > target) return;
                    if (!double.TryParse(f.GetValueOrDefault("dts_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var dts)) dts = pts;
                    if (best == null || pts - source.StartSeconds > best.Pts) best = new(pts - source.StartSeconds, dts - source.StartSeconds);
                }, ct).ConfigureAwait(false);
            if (r.Code != 0) return null;
            if (best != null) return best;
        }
        return null;
    }

    public async Task<IReadOnlyList<double>> FrameTimesAsync(string path, SourceProbe source, int stream, double from, double to, CancellationToken ct)
    {
        static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        bool whole = to == double.MaxValue;
        var args = new List<string> { "-v", "error", "-protocol_whitelist", "file", "-select_streams", stream.ToString(CultureInfo.InvariantCulture) };
        if (!whole) args.AddRange(new[] { "-read_intervals", N(Math.Max(0, source.StartSeconds + from - 30)) + "%" + N(source.StartSeconds + to + 1) });
        args.AddRange(new[] { "-show_entries", "packet=pts_time,flags", "-of", "compact=p=0", "file:" + path });
        var times = new List<double>();
        var r = await RunAsync(_ffprobe, args, line =>
        {
            var f = line.Split('|').Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
            if (f.GetValueOrDefault("flags", "").Contains('D')) return;      // never shown
            // Containers round timestamps, so a frame within a millisecond of a boundary counts as on it.
            if (double.TryParse(f.GetValueOrDefault("pts_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)
                && (whole || pts - source.StartSeconds >= from - 0.001 && pts - source.StartSeconds < to - 0.001)) times.Add(pts - source.StartSeconds);
        }, ct).ConfigureAwait(false);
        if (r.Code != 0) return Array.Empty<double>();
        times.Sort();       // packets arrive in decode order
        return times;
    }

    public static IReadOnlyList<string> Arguments(string source, string tempOutput, ConversionPreset p, bool hasCover = false,
        IReadOnlyDictionary<int, string>? coverFiles = null, string? chapterFile = null, string? subtitleFile = null)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:1",
            "-protocol_whitelist", "file", "-i", "file:" + source };
        if (p.Remux is { } remux)
        {
            var art = remux.Art?.Edit;
            bool matroska = p.Muxer is "matroska" or "webm";
            // Outside Matroska a new picture is a second input. Index -1 stands for it.
            string? picture = null;
            if (art != null && art.Action != ArtworkAction.Remove) picture = coverFiles![-1];
            if (picture != null && !matroska) a.AddRange(new[] { "-f", art!.Png ? "png_pipe" : "jpeg_pipe", "-i", "file:" + picture });
            if (remux.Chapters != null)
                a.AddRange(new[] { "-protocol_whitelist", "file", "-f", "ffmetadata", "-i", "file:" + chapterFile });
            if (remux.Subtitles?.Edit.Add is { } extra)
                a.AddRange(new[] { "-protocol_whitelist", "file", "-f", SubtitleRules.Demuxer(extra.Path), "-i", "file:" + subtitleFile });
            // Input seeking: it has to come before -i.
            if (remux.Clip is { Seek: > 0 } from) a.InsertRange(a.IndexOf("-i"), new[] { "-ss", from.Seek.ToString("0.######", CultureInfo.InvariantCulture) });
            if (remux.Clip is { Trim: > 0 } lead) a.AddRange(new[] { "-ss", lead.Trim.ToString("0.######", CultureInfo.InvariantCulture) });
            // Some FFmpeg versions keep sound from before an MPEG-TS seek point. As an output option, -ss drops it.
            if (remux.Clip is { DropPreRoll: true }) a.AddRange(new[] { "-ss", "0" });
            if (remux.Clip is { } cut) a.AddRange(new[] { "-t", cut.Length.ToString("0.######", CultureInfo.InvariantCulture), "-avoid_negative_ts", "make_zero" });
            // Matroska cover art is extracted first and attached again: a plain copy would turn it into a video track.
            var streams = remux.Streams.Where(s => art?.Action != ArtworkAction.Remove || s.Index != art.Target).ToList();
            if (art?.Action == ArtworkAction.Add)
                streams.Add(new MediaStreamInfo(-1, MediaStreamType.AttachedPicture, art.Png ? "png" : "mjpeg")
                    { Dispositions = new[] { "attached_pic" }, Tags = new Dictionary<string, string> { ["comment"] = "Cover (front)" } });
            bool IsNew(MediaStreamInfo s) => art != null && art.Action != ArtworkAction.Remove && (s.Index == -1 || s.Index == art.Target);
            var covers = streams.Where(s => matroska && (coverFiles?.ContainsKey(s.Index) == true || IsNew(s))).ToList();
            var mapped = streams.Where(s => !covers.Contains(s)).ToList();
            for (int n = 0; n < mapped.Count; n++)
            {
                var s = mapped[n];
                bool subtitle = remux.Subtitles != null && s.Index == SubtitleRules.NewIndex;
                a.AddRange(new[] { "-map", subtitle ? "1:s:0" : IsNew(s) ? "1:v:0" : "0:" + s.Index.ToString(CultureInfo.InvariantCulture) });
                if (!IsNew(s)) continue;
                foreach (var key in new[] { "comment", "title" })      // keep the replaced picture's description
                    if (s.Tags.TryGetValue(key, out var text)) a.AddRange(new[] { $"-metadata:s:{n}", key + "=" + text });
            }
            if (remux.Exact == null) a.AddRange(new[] { "-c", "copy" });
            else a.AddRange(ExactClipRules.CodecArguments(p, remux));
            a.AddRange(new[] { "-map_metadata", remux.KeepMetadata ? "0" : "-1", "-map_chapters", remux.Chapters != null ? "1" : remux.KeepChapters ? "0" : "-1" });
            for (int n = 0; n < mapped.Count; n++)
            {
                var s = mapped[n];
                // Languages, titles and file names of attachments stay even when file metadata is dropped.
                if (!remux.KeepMetadata) a.AddRange(new[] { $"-map_metadata:s:{n}", "0:s:" + s.Index.ToString(CultureInfo.InvariantCulture) });
                if (s.Type != MediaStreamType.Attachment)
                    a.AddRange(new[] { $"-disposition:{n}", s.Dispositions.Count == 0 ? "0" : string.Join('+', s.Dispositions) });
            }
            for (int n = 0; n < covers.Count; n++)
            {
                var added = IsNew(covers[n]);
                var png = added ? art!.Png : covers[n].Codec == "png";
                var name = covers[n].Tags.TryGetValue("filename", out var old) ? old : "cover";
                if (added) name = Path.GetFileNameWithoutExtension(name) + (png ? ".png" : ".jpg");
                else if (!covers[n].Tags.ContainsKey("filename")) name += png ? ".png" : ".jpg";
                var at = (mapped.Count + n).ToString(CultureInfo.InvariantCulture);
                a.AddRange(new[] { "-attach", "file:" + (added ? picture! : coverFiles![covers[n].Index]),
                    $"-metadata:s:{at}", "mimetype=" + (png ? "image/png" : "image/jpeg"),
                    $"-metadata:s:{at}", "filename=" + name });
            }
            if (remux.Subtitles is { } subtitles)
                for (int n = 0; n < mapped.Count; n++)
                {
                    var s = mapped[n];
                    var change = subtitles.Edit.Changes.FirstOrDefault(c => c.Index == s.Index);
                    if (change == null && s.Index != SubtitleRules.NewIndex) continue;      // untouched tracks keep their tags
                    a.AddRange(new[] { $"-metadata:s:{n}", "language=" + (s.Language ?? "") });
                    if (SubtitleRules.CanStoreTitle(p)) a.AddRange(new[] { $"-metadata:s:{n}", "title=" + (s.Title ?? "") });
                }
            if (remux.Edit is { } edit)
                foreach (var (key, value) in edit.Edits)
                {
                    // Remove the other spellings, so a player cannot keep showing the old value.
                    var names = key switch { "date" => new[] { "year", "DATE_RELEASED" }, "track" => new[] { "tracknumber", "PART_NUMBER" }, _ => Array.Empty<string>() };
                    var targets = MetadataRules.TagsOnStream(edit.Extension)
                        ? mapped.Select((s, n) => (s, n)).Where(x => x.s.Type == MediaStreamType.Audio).Select(x => $"-metadata:s:{x.n}").ToArray()
                        : new[] { "-metadata" };
                    foreach (var target in targets)
                    {
                        a.AddRange(new[] { target, key + "=" + value });
                        foreach (var other in names) a.AddRange(new[] { target, other + "=" });
                    }
                }
            if (p.Muxer == "matroska" || p.Muxer == "webm" && remux.Subtitles != null) a.AddRange(new[] { "-default_mode", "passthrough" });
            if (p.Muxer is "mp4" or "mov" || p.Muxer == "ipod" && (p.Remux.Edit != null || p.Remux.Art != null || p.Remux.Chapters != null)) a.AddRange(new[] { "-movflags", "+faststart" });
        }
        else if (p.AudioStream is { } stream)
        {
            var i = stream.ToString(CultureInfo.InvariantCulture);
            if (p.CoverStream is { } art)
                a.AddRange(new[] { "-map", "0:" + i, "-map", "0:" + art.ToString(CultureInfo.InvariantCulture), "-c:v", "copy", "-disposition:v:0", "attached_pic" });
            else a.AddRange(new[] { "-map", "0:" + i, "-vn" });
            a.AddRange(new[] { "-sn", "-dn" });
        }
        else if (p.FromAudio)
        {
            // The picture is the cover art held on a loop, or a black screen; -shortest in the preset ends it with the audio.
            if (hasCover) a.AddRange(new[] { "-filter_complex", "[0:v:0]loop=loop=-1:size=1,fps=2,scale=trunc(iw/2)*2:trunc(ih/2)*2,format=yuv420p[v]", "-map", "[v]" });
            else a.AddRange(new[] { "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=2", "-map", "1:v:0", "-pix_fmt", "yuv420p" });
            a.AddRange(new[] { "-map", "0:a:0", "-sn", "-dn" });
        }
        else if (p.Video) a.AddRange(new[] { "-map", "0:V:0" }); else a.Add("-vn");
        if (p.Remux == null && !p.FromAudio && p.AudioStream == null) a.AddRange(new[] { "-map", p.Video ? "0:a:0?" : "0:a:0", "-sn", "-dn" });
        a.AddRange(p.Args);
        a.AddRange(new[] { "-f", p.Muxer, "-y", "file:" + tempOutput });   // -y only ever applies to our unique temp name
        return a;
    }

    public async Task<EngineResult> RunAsync(string source, string tempOutput, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
    {
        if (preset.Burn != null) return await BurnAsync(source, tempOutput, preset, progress, ct).ConfigureAwait(false);
        double done = 0; double? speed = null;
        bool cover = preset.FromAudio && (await ProbeAsync(source, ct).ConfigureAwait(false))?.HasCover == true;
        var covers = new Dictionary<int, string>();
        var chapterFile = preset.Remux?.Chapters != null ? tempOutput + ".chapters.txt" : null;
        var external = preset.Remux?.Subtitles?.Edit.Add;
        var subtitleFile = external != null ? tempOutput + ".sub" + Path.GetExtension(external.Path).ToLowerInvariant() : null;
        try
        {
            if (external != null)
            {
                // Work from our own copy, checked against what the user picked.
                var (data, error) = SubtitleRules.ReadFile(external.Path);
                if (data == null) return new(false, error!);
                if (SubtitleRules.Hash(data) != external.Sha256) return new(false, "The subtitle file changed since it was chosen.");
                await File.WriteAllBytesAsync(subtitleFile!, data, ct).ConfigureAwait(false);
            }
            if (preset.Remux?.Art?.Edit is { Image: { } chosen } change)
            {
                // Work from our own copy, checked against what the user picked.
                var data = await File.ReadAllBytesAsync(chosen, ct).ConfigureAwait(false);
                if (ArtworkRules.Hash(data) != change.ImageSha256) return new(false, "The image changed since it was chosen.");
                covers[-1] = tempOutput + (change.Png ? ".art.png" : ".art.jpg");
                await File.WriteAllBytesAsync(covers[-1], data, ct).ConfigureAwait(false);
            }
            if (preset.Remux is { } plan && (plan.Edit != null || plan.Art != null || plan.Chapters != null || plan.Subtitles != null) && preset.Muxer is "matroska" or "webm")
                foreach (var art in plan.Streams.Where(s => s.IsAttachedPicture && s.Index != plan.Art?.Edit.Target))
                {
                    var i = art.Index.ToString(CultureInfo.InvariantCulture);
                    var file = tempOutput + ".cover" + i;
                    covers[art.Index] = file;
                    var got = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-nostdin", "-v", "error", "-protocol_whitelist", "file", "-i", "file:" + source,
                        "-map", "0:" + i, "-c", "copy", "-frames:v", "1", "-update", "1", "-f", "image2", "-y", "file:" + file }, null, ct).ConfigureAwait(false);
                    if (got.Code != 0) return new(false, "The cover art could not be preserved. " + LastLines(got.Code, got.Err));
                }
            if (preset.Remux?.Chapters is { } chapters)
                await File.WriteAllTextAsync(chapterFile!, ChapterEditRules.Export(chapters.Chapters), new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
            var r = await RunAsync(_ffmpeg, Arguments(source, tempOutput, preset, cover, covers, chapterFile, subtitleFile), line =>
            {
                ConversionRules.ReadProgressLine(line, ref done, ref speed, out bool end);
                if (end) progress(done, speed);
            }, ct).ConfigureAwait(false);
            return r.Code == 0 ? new(true, "") : new(false, LastLines(r.Code, r.Err));
        }
        finally
        {
            foreach (var file in covers.Values.Append(chapterFile).Append(subtitleFile).OfType<string>())
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover temporary picture is harmless */ }
        }
    }

    public async Task<byte[]?> PictureAsync(string path, int stream, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"vexora-{Guid.NewGuid():N}.picture");
        try
        {
            // rawvideo writes the stored packet as it is: the original JPEG or PNG.
            var r = await RunAsync(_ffmpeg, new[] { "-hide_banner", "-nostdin", "-v", "error", "-protocol_whitelist", "file", "-i", "file:" + path,
                "-map", "0:" + stream.ToString(CultureInfo.InvariantCulture), "-c", "copy", "-frames:v", "1", "-f", "rawvideo", "-y", "file:" + file }, null, ct).ConfigureAwait(false);
            return r.Code == 0 && File.Exists(file) && new FileInfo(file).Length > 0 ? await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false) : null;
        }
        finally
        {
            try { File.Delete(file); }     // only our own temporary file
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<bool> DecodesAsync(string image, bool png, CancellationToken ct) =>
        (await RunAsync(_ffmpeg, new[] { "-hide_banner", "-nostdin", "-v", "error", "-xerror", "-err_detect", "explode", "-protocol_whitelist", "file",
            "-f", png ? "png_pipe" : "jpeg_pipe", "-i", "file:" + image, "-f", "null", "-" }, null, ct).ConfigureAwait(false)).Code == 0;

    private static string LastLines(int code, string err)
    {
        var error = string.Join(" ", err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
        return error.Length > 0 ? error : $"FFmpeg exited with code {code}.";
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IEnumerable<string> args, Action<string>? onLine, CancellationToken ct, string? directory = null)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // FFmpeg and FFprobe write UTF-8; the Windows default code page would garble titles and tags.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        if (directory != null) psi.WorkingDirectory = directory;
        foreach (var a in args) psi.ArgumentList.Add(a);      // no shell, no quoting problems
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + Path.GetFileName(exe));
        using var kill = ct.Register(() => { try { process.Kill(true); } catch { /* already gone */ } });

        var errors = new Queue<string>();
        var err = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } l)
            {
                errors.Enqueue(l);
                if (errors.Count > 20) errors.Dequeue();      // bounded: a damaged file can print millions of lines
            }
        });
        var output = new System.Text.StringBuilder();
        while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (onLine != null) onLine(line); else output.Append(line).Append('\n');
        }
        await err.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (process.ExitCode, output.ToString(), string.Join('\n', errors));
    }
}
