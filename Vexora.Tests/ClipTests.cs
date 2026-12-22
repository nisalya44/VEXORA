using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ClipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxclip").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset C(string id) => RemuxRules.Containers.First(p => p.Id == id);
    private static readonly MediaStreamInfo V = new(0, MediaStreamType.Video, "h264");
    private static readonly MediaStreamInfo A = new(1, MediaStreamType.Audio, "aac");
    private static readonly SourceProbe Film = new(true, true, 20, 20, 20, "") { Streams = new[] { V, A } };

    [Fact] public void TimesParseAndRangesAreValidated()
    {
        Assert.True(ClipRules.TryParse("01:02:03.5", out var s)); Assert.Equal(3723.5, s);
        Assert.True(ClipRules.TryParse("90", out s)); Assert.Equal(90.0, s);
        foreach (var bad in new[] { "", "-1", "1:75", "a", "1.5:00", "1:2:3:4" }) Assert.False(ClipRules.TryParse(bad, out _), bad);
        Assert.Null(ClipRules.Validate(new(1, 20), 20));
        Assert.NotNull(ClipRules.Validate(new(5, 5), 20));
        Assert.NotNull(ClipRules.Validate(new(9, 3), 20));
        Assert.NotNull(ClipRules.Validate(new(1, 21), 20));
        Assert.NotNull(ClipRules.Validate(new(1, 2), null));
    }

    [Fact] public void SeeksToTheKeyframeAndOnlyCopies()
    {
        var plan = new RemuxPlan(new[] { V, A }, true, true) { Clip = ClipRules.Plan(new(10, 14), new(8, 7.9), false) };
        var args = FfmpegEngine.Arguments("in.mkv", "out", C("remux-mkv") with { Remux = plan }).ToList();
        Assert.True(args.IndexOf("-ss") < args.IndexOf("-i"));
        Assert.Equal("8.2", args[args.IndexOf("-ss") + 1]);
        Assert.Equal("5.8", args[args.IndexOf("-t") + 1]);
        Assert.Equal("copy", args[args.IndexOf("-c") + 1]);
    }

    [Fact] public void ClipsPersistNeverReuseANameAndRefuseIdenticalOnes()
    {
        var src = Path.Combine(_dir, "film.mkv"); File.WriteAllText(src, "s");
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => null, _ => long.MaxValue);
        var q = Q();
        Assert.Null(q.AddClip(src, Film, new[] { V, A }, C("remux-mkv"), _dir, "film", new(1, 3)).Error);   // same name as the source
        Assert.Null(q.AddClip(src, Film, new[] { V, A }, C("remux-mkv"), _dir, "film.mkv", new(4, 6)).Error);
        Assert.NotNull(q.AddClip(src, Film, new[] { V, A }, C("remux-mkv"), _dir, "other", new(1, 3)).Error);
        Assert.NotNull(q.AddClip(src, Film, new[] { V }, C("remux-mkv"), _dir, "..\\x", new(1, 3)).Error);
        Assert.Equal(1, q.AddRemux(src, Film, new[] { V, A }, C("remux-mkv"), _dir).Added);        // a whole remux is a different job
        var jobs = Q().Jobs;
        Assert.Equal(new[] { "film (2).mkv", "film (3).mkv" }, jobs.Take(2).Select(j => Path.GetFileName(j.Output)).ToArray());
        Assert.Equal(new ClipRange(4, 6), jobs[1].Remux!.Clip);
    }

    private sealed class Broken : IConversionEngine
    {
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string> { "matroska" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(Film);
        public Task<Keyframe?> KeyframeBeforeAsync(string path, SourceProbe source, int stream, double seconds, CancellationToken ct) => Task.FromResult<Keyframe?>(new(0, 0));
        public Task<EngineResult> RunAsync(string s, string t, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        { File.WriteAllText(t, "partial"); return Task.FromResult(new EngineResult(false, "disk error")); }
    }

    [Fact] public async Task AFailedClipLeavesNothingAndRetriesWithTheSameRange()
    {
        var src = Path.Combine(_dir, "film.mkv"); File.WriteAllText(src, "s");
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => new Broken(), _ => long.MaxValue);
        q.AddClip(src, Film, new[] { V, A }, C("remux-mkv"), _dir, "cut", new(1, 3));
        q.Start(); await q.Idle.WaitAsync(TimeSpan.FromSeconds(30));
        var job = q.Jobs.Single();
        Assert.Equal(QueueStatus.Failed, job.Status);
        Assert.Contains("disk error", job.Message);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
        Assert.False(File.Exists(job.Output));
        q.Retry(new[] { job.Id });
        Assert.Equal(new ClipRange(1, 3), q.Jobs.Single().Remux!.Clip);
    }

    private static void Ffmpeg(FfmpegEngine e, params string[] args)
    {
        var psi = new ProcessStartInfo(e.Location) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegClipsStartOnKeyframesAcrossContainers()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;   // FFmpeg not installed
        string P(string n) => Path.Combine(_dir, n);
        File.WriteAllText(P("s.srt"), "1\n00:00:01,000 --> 00:00:02,000\na\n\n2\n00:00:09,000 --> 00:00:12,000\nb\n");
        File.WriteAllText(P("m.txt"), ";FFMETADATA1\ntitle=T\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=5000\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=5000\nEND=20000\n");
        // A keyframe every 4 s, with B-frames.
        Ffmpeg(engine, "-f", "lavfi", "-i", "testsrc=s=160x120:r=25:d=20", "-f", "lavfi", "-i", "sine=d=20", "-i", P("s.srt"), "-i", P("m.txt"),
            "-map", "0", "-map", "1", "-map", "2", "-map_metadata", "3", "-map_chapters", "3",
            "-c:v", "libx264", "-g", "100", "-keyint_min", "100", "-sc_threshold", "0", "-c:a", "aac", "-c:s", "srt", P("a.mkv"));
        Ffmpeg(engine, "-i", P("a.mkv"), "-map", "0:0", "-map", "0:1", "-c", "copy", P("a.mp4"));
        Ffmpeg(engine, "-i", P("a.mkv"), "-map", "0:0", "-map", "0:1", "-c", "copy", P("a.ts"));
        Ffmpeg(engine, "-i", P("a.mkv"), "-map", "0:1", "-c", "copy", P("a.m4a"));

        int n = 0;
        async Task Clip(string from, string id, double start, double end, double begins)
        {
            var probe = (await engine.ProbeAsync(P(from), default))!;
            var c = C(id); var to = P("out" + n++ + c.Extension);
            var settings = new RemuxSettings { Streams = ClipRules.Recommended(c, probe).Select(RemuxStreamPick.From).ToArray(), Clip = new(start, end) };
            var before = new FileInfo(P(from)).Length;
            var r = await new ConversionService(engine).ConvertAsync(new(P(from), to, c) { Remux = settings }, null, default);
            Assert.True(r.State == ConversionState.Completed, $"{from}>{id} {start}-{end}: {r.Message}");
            var made = (await engine.ProbeAsync(to, default))!;
            var length = made.Streams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio).Max(s => s.Seconds) ?? made.Seconds!.Value;
            Assert.True(Math.Abs(length - (end - begins)) < 0.5, $"{from}>{id} {start}-{end}: {length}s");
            Assert.Equal(before, new FileInfo(P(from)).Length);
            // Sound must not lead the picture into a transport stream clip.
            var picture = made.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            if (picture != null && probe.IsTransportStream)
                foreach (var sound in made.Streams.Where(s => s.Type == MediaStreamType.Audio))
                    Assert.True(Math.Abs(picture.StartSeconds!.Value - sound.StartSeconds!.Value) < 0.3, $"{from}>{id} {start}-{end}: out of step");
        }

        var source = (await engine.ProbeAsync(P("a.mkv"), default))!;
        var key = await engine.KeyframeBeforeAsync(P("a.mkv"), source, 0, 10, default);
        Assert.True(Math.Abs(key!.Pts - 8) < 0.2, "keyframe " + key.Pts);
        foreach (var from in new[] { "a.mkv", "a.mp4", "a.ts" })
        foreach (var to in new[] { "remux-mkv", "remux-mp4", "remux-ts" })
        {
            await Clip(from, to, 10, 14, 8);
            await Clip(from, to, 8.1, 11, 8);
        }
        // A transport stream whose timestamps start far from zero, as broadcast recordings do.
        Ffmpeg(engine, "-i", P("a.mkv"), "-map", "0:0", "-map", "0:1", "-c", "copy", "-output_ts_offset", "3600", P("late.ts"));
        foreach (var to in new[] { "remux-mkv", "remux-mp4", "remux-ts" })
        {
            await Clip("late.ts", to, 10, 14, 8);
            await Clip("late.ts", to, 13, 19, 12);
        }
        await Clip("a.mp4", "remux-mov", 0, 5, 0);
        await Clip("a.mkv", "remux-mkv", 17, 20, 16);
        await Clip("a.m4a", "remux-mp4", 3.5, 7.5, 3.5);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }
}
