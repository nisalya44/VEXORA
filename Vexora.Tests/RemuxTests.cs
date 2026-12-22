using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class RemuxTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxremux").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset C(string id) => RemuxRules.Containers.First(p => p.Id == id);
    private static readonly MediaStreamInfo V = new(0, MediaStreamType.Video, "h264") { Seconds = 10 };
    private static readonly MediaStreamInfo A = new(2, MediaStreamType.Audio, "aac") { Seconds = 10, Language = "eng", IsDefault = true };
    private static readonly MediaStreamInfo S = new(5, MediaStreamType.Subtitle, "subrip") { Language = "sin", IsForced = true };
    private static readonly SourceProbe Film = new(true, true, 10, 10, 10, "") { Streams = new[] { V, A, S } };
    private static RemuxSettings Pick(params MediaStreamInfo[] s) => new() { Streams = s.Select(RemuxStreamPick.From).ToArray() };

    private sealed class FakeEngine : IConversionEngine
    {
        public SourceProbe Output = Film with { Streams = new[] { V } };
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string> { "matroska" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(path.EndsWith(".vxpart") ? Output : Film);
        public Task<EngineResult> RunAsync(string s, string temp, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        { File.WriteAllText(temp, "x"); return Task.FromResult(new EngineResult(true, "")); }
    }

    private string File_(string name, string text = "s") { var p = Path.Combine(_dir, name); File.WriteAllText(p, text); return p; }

    [Fact] public void MapsAbsoluteIndicesAndOnlyCopies()
    {
        var args = FfmpegEngine.Arguments("in.mkv", "out", C("remux-mkv") with { Remux = new(new[] { V, S }, true, true) });
        var maps = args.Select((a, i) => (a, i)).Where(x => x.a == "-map").Select(x => args[x.i + 1]).ToArray();
        Assert.Equal(new[] { "0:0", "0:5" }, maps);
        Assert.Equal("copy", args[args.ToList().IndexOf("-c") + 1]);
        Assert.DoesNotContain("-c:v", args);
        Assert.DoesNotContain("-sn", args);
    }

    [Fact] public void RefusesUnsupportedCombinations()
    {
        Assert.NotNull(RemuxRules.WhyNot(C("remux-mp4"), S));
        Assert.NotNull(RemuxRules.WhyNot(C("remux-webm"), V));
        Assert.Null(RemuxRules.WhyNot(C("remux-mkv"), S));
        Assert.Null(RemuxRules.Plan(C("remux-mp4"), Pick(V, S), Film).Plan);
        Assert.NotNull(RemuxRules.Validate(Pick(S, A), C("remux-srt")));
        Assert.Equal(new[] { 0, 2 }, RemuxRules.Recommended(C("remux-mp4"), Film).Select(x => x.Index).ToArray());
    }

    [Fact] public void ChangedSourceStreamIsRefused() =>
        Assert.NotNull(RemuxRules.Plan(C("remux-mkv"), Pick(A with { Codec = "ac3" }), Film).Error);

    [Fact] public void JobsSurviveRestartRejectDuplicatesAndGetUniqueNames()
    {
        var src = File_("film.mkv"); File_("film_remux.mkv");
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => new FakeEngine(), _ => long.MaxValue);
        var q = Q();
        Assert.Equal(1, q.AddRemux(src, Film, new[] { S, V }, C("remux-mkv"), _dir, false, false).Added);
        Assert.Equal(0, q.AddRemux(src, Film, new[] { V, S }, C("remux-mkv"), _dir, false, false).Added);
        var job = Q().Jobs.Single();
        Assert.Equal("film_remux (2).mkv", Path.GetFileName(job.Output));
        Assert.Equal(new[] { 0, 5 }, job.Remux!.Streams.Select(x => x.Index).ToArray());
        Assert.False(job.Remux.KeepMetadata);
    }

    [Fact] public void OldQueueFilesStillLoad()
    {
        File_("conversion-queue.json", "[{\"Id\":\"a\",\"Source\":\"s.mp4\",\"Output\":\"o.mkv\",\"PresetId\":\"mkv\",\"Status\":\"Queued\"}]");
        Assert.Null(new ConversionQueueStore(_dir).Load().Single().Remux);
    }

    [Fact] public async Task FailedValidationKeepsTheExistingDestinationAndRemovesTheTempFile()
    {
        var src = File_("film.mkv"); var dest = File_("out.mkv", "keep");
        var result = await new ConversionService(new FakeEngine(), _ => long.MaxValue)
            .ConvertAsync(new(src, dest, C("remux-mkv"), true) { Remux = Pick(V, A) }, null, default);
        Assert.Equal(ConversionState.Failed, result.State);
        Assert.Equal("keep", File.ReadAllText(dest));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    private static void Ffmpeg(FfmpegEngine e, params string[] args)
    {
        var psi = new ProcessStartInfo(e.Location) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegRemuxKeepsStreamsAndExportsSubtitles()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;   // FFmpeg not installed
        var srt = File_("s.srt", "1\n00:00:00,500 --> 00:00:03,000\nhello\n");
        var meta = File_("m.txt", ";FFMETADATA1\ntitle=Film\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=2000\ntitle=One\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=2000\nEND=4000\ntitle=Two\n");
        var art = Path.Combine(_dir, "c.jpg"); var font = File_("f.ttf", "not really a font");
        Ffmpeg(engine, "-v", "error", "-f", "lavfi", "-i", "color=red:s=64x64", "-frames:v", "1", art);
        var src = Path.Combine(_dir, "src.mkv");
        Ffmpeg(engine, "-v", "error", "-f", "lavfi", "-i", "testsrc=s=160x120:r=25:d=4", "-f", "lavfi", "-i", "sine=d=4", "-i", srt, "-i", meta,
            "-map", "0", "-map", "1", "-map", "1", "-map", "2", "-map_metadata", "3", "-map_chapters", "3",
            "-c:v", "libx264", "-c:a", "aac", "-c:s", "srt",
            "-metadata:s:1", "language=eng", "-metadata:s:2", "language=sin", "-metadata:s:2", "title=Dub",
            "-metadata:s:3", "language=sin", "-disposition:1", "default", "-disposition:2", "0", "-disposition:3", "forced",
            "-attach", font, "-metadata:s:4", "mimetype=font/ttf", "-default_mode", "passthrough", src);

        var probe = (await engine.ProbeAsync(src, default))!;
        Assert.Equal(5, probe.Streams.Count);
        Assert.Equal(2, probe.ChapterCount);

        async Task<(ConversionResult R, SourceProbe Out)> Run(string from, SourceProbe p, string id, params MediaStreamInfo[] streams)
        {
            var c = C(id); var to = Path.Combine(_dir, Guid.NewGuid().ToString("N") + c.Extension);
            var r = await new ConversionService(engine).ConvertAsync(new(from, to, c) { Remux = Pick(streams) }, null, default);
            Assert.True(r.State == ConversionState.Completed, id + ": " + r.Message);
            return (r, (await engine.ProbeAsync(to, default))!);
        }

        Assert.NotNull(RemuxRules.WhyNot(C("remux-mkv"), new(9, MediaStreamType.AttachedPicture, "mjpeg")));
        var all = await Run(src, probe, "remux-mkv", probe.Streams.ToArray());
        Assert.Equal("Stream copy completed (no re-encoding).", all.R.Message);
        Assert.True(all.Out.Streams.Single(x => x.Type == MediaStreamType.Subtitle).IsForced);

        var some = await Run(src, probe, "remux-mp4", probe.Streams[0], probe.Streams[2]);
        Assert.Equal(1, some.Out.Streams.Count(x => x.Type == MediaStreamType.Audio));
        await Run(src, probe, "remux-mov", probe.Streams[0], probe.Streams[1]);
        await Run(src, probe, "remux-ts", probe.Streams[0], probe.Streams[1], probe.Streams[2]);
        await Run(src, probe, "remux-srt", probe.Streams[3]);

        // Cover art in MP4 stays cover art.
        var covered = Path.Combine(_dir, "cover.mp4");
        Ffmpeg(engine, "-v", "error", "-i", src, "-i", art, "-map", "0:0", "-map", "0:1", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic", covered);
        var cp = (await engine.ProbeAsync(covered, default))!;
        var pic = cp.Streams.Single(x => x.IsAttachedPicture);
        var kept = await Run(covered, cp, "remux-mp4", cp.Streams.Where(x => x.Type != MediaStreamType.Data).ToArray());
        Assert.Contains(kept.Out.Streams, x => x.IsAttachedPicture && x.Codec == pic.Codec);
    }

    [Fact] public async Task CancellingARemuxLeavesNothingBehind()
    {
        var src = File_("film.mkv");
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var dest = Path.Combine(_dir, "o.mkv");
        var r = await new ConversionService(new FakeEngine()).ConvertAsync(new(src, dest, C("remux-mkv")) { Remux = Pick(V) }, null, cts.Token);
        Assert.Equal(ConversionState.Cancelled, r.State);
        Assert.False(File.Exists(dest));
    }
}
