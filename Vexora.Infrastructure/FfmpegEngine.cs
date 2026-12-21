using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Runs a user-installed FFmpeg as a separate process. Nothing from FFmpeg is linked into or shipped with VEXORA.</summary>
public sealed class FfmpegEngine : IConversionEngine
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
        return new(names, Names(muxers.Out)) { Hardware = working };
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
        var r = await RunAsync(_ffprobe, new[] { "-v", "error", "-protocol_whitelist", "file", "-show_format", "-show_streams", "-of", "json", "file:" + path }, null, ct).ConfigureAwait(false);
        if (r.Code != 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(r.Out);
            static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            static double? Seconds(JsonElement e) => double.TryParse(Text(e, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : null;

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
            static int? Number(JsonElement e, string name) => !e.TryGetProperty(name, out var v) ? null
                : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
                : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : null;
            if (!doc.RootElement.TryGetProperty("streams", out var streams)) return null;
            foreach (var s in streams.EnumerateArray())
            {
                var type = Text(s, "codec_type");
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
            if (!video && !audio) return null;
            if (cover && !video) parts.Add("Cover art");
            if (total is { } t) parts.Add(TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss"));
            var fileTags = doc.RootElement.TryGetProperty("format", out var format) ? Tags(format) : new();
            return new(video, audio, vs, asec, total, string.Join("  •  ", parts), cover && !video)
            {
                AudioTracks = tracks, Tags = fileTags, CoverIndex = coverIndex, CoverCodec = coverCodec,
            };
        }
        catch (JsonException) { return null; }
    }

    public static IReadOnlyList<string> Arguments(string source, string tempOutput, ConversionPreset p, bool hasCover = false)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-v", "error", "-nostats", "-progress", "pipe:1",
            "-protocol_whitelist", "file", "-i", "file:" + source };
        if (p.AudioStream is { } stream)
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
        if (!p.FromAudio && p.AudioStream == null) a.AddRange(new[] { "-map", p.Video ? "0:a:0?" : "0:a:0", "-sn", "-dn" });
        a.AddRange(p.Args);
        a.AddRange(new[] { "-f", p.Muxer, "-y", "file:" + tempOutput });   // -y only ever applies to our unique temp name
        return a;
    }

    public async Task<EngineResult> RunAsync(string source, string tempOutput, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
    {
        double done = 0; double? speed = null;
        bool cover = preset.FromAudio && (await ProbeAsync(source, ct).ConfigureAwait(false))?.HasCover == true;
        var r = await RunAsync(_ffmpeg, Arguments(source, tempOutput, preset, cover), line =>
        {
            ConversionRules.ReadProgressLine(line, ref done, ref speed, out bool end);
            if (end) progress(done, speed);
        }, ct).ConfigureAwait(false);
        if (r.Code == 0) return new(true, "");
        var error = string.Join(" ", r.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
        return new(false, error.Length > 0 ? error : $"FFmpeg exited with code {r.Code}.");
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IEnumerable<string> args, Action<string>? onLine, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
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
