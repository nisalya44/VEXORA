using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class RemuxBatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxbatch").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset C(string id) => RemuxRules.Containers.First(p => p.Id == id);
    private static SourceProbe Probe(params MediaStreamInfo[] s) => new(true, true, 4, 4, 4, "") { Streams = s };
    private static readonly SourceProbe One = Probe(new(0, MediaStreamType.Video, "h264"), new(1, MediaStreamType.Audio, "aac"));
    private static readonly SourceProbe Two = Probe(new(0, MediaStreamType.Audio, "opus"), new(3, MediaStreamType.Video, "h264"));

    private RemuxBatchItem Item(string relative, SourceProbe? probe)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "s");
        return new(path) { Probe = probe };
    }

    private sealed class Hanging : IConversionEngine
    {
        public readonly TaskCompletionSource Started = new();
        private int _runs;
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string> { "matroska" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(One);
        public async Task<EngineResult> RunAsync(string s, string t, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        {
            File.WriteAllText(t, "partial");
            if (++_runs == 1) { Started.SetResult(); await Task.Delay(Timeout.Infinite, ct); }
            return new(true, "");
        }
    }

    [Fact] public async Task CancellingTheRunningJobCleansUpAndContinuesWithTheNext()
    {
        var engine = new Hanging();
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => engine, _ => long.MaxValue);
        q.AddRemuxBatch(new[] { Item("x.mkv", One), Item("y.mkv", One) }, C("remux-mkv"), _dir);
        q.Start();
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        q.CancelActive();
        await q.Idle.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { QueueStatus.Cancelled, QueueStatus.Completed }, q.Jobs.Select(j => j.Status).ToArray());
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
        Assert.False(File.Exists(q.Jobs[0].Output));
    }

    private sealed class Engine : IConversionEngine
    {
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string> { "matroska" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(One);
        public Task<EngineResult> RunAsync(string s, string t, ConversionPreset p, Action<double, double?> progress, CancellationToken ct) => Task.FromResult(new EngineResult(false, "no"));
    }
    private ConversionQueueService Queue() => new(new ConversionQueueStore(_dir), () => new Engine(), _ => long.MaxValue);

    [Fact] public void EachFileGetsItsOwnMappingAndAUniqueNameThatSurvivesRestart()
    {
        var items = new[] { Item("a/film.mkv", One), Item("b/film.mkv", Two) };
        var result = Queue().AddRemuxBatch(items, C("remux-mkv"), _dir);
        Assert.Equal(2, result.Added);
        var jobs = Queue().Jobs;
        Assert.Equal(new[] { "film_remux.mkv", "film_remux (2).mkv" }, jobs.Select(j => Path.GetFileName(j.Output)).ToArray());
        Assert.Equal(new[] { 0, 1 }, jobs[0].Remux!.Streams.Select(s => s.Index).ToArray());
        Assert.Equal(new[] { 0, 3 }, jobs[1].Remux!.Streams.Select(s => s.Index).ToArray());
    }

    [Fact] public void BadFilesAreReportedAndTheRestAreStillQueued()
    {
        var bad = Item("bad.mkv", null); bad.ProbeError = "Could not be read as media.";
        var none = Item("none.mkv", One); none.Custom = new();
        var q = Queue();
        var result = q.AddRemuxBatch(new[] { bad, none, Item("good.mkv", One) }, C("remux-mkv"), _dir);
        Assert.Equal(1, result.Added);
        Assert.Equal(2, result.Rejected.Count);
        Assert.Equal(1, q.AddRemuxBatch(new[] { Item("good.mkv", One), Item("new.mkv", One) }, C("remux-mkv"), _dir).Added);
    }

    [Fact] public void RecommendationIsPerFileAndCustomTicksStayWithTheirFile()
    {
        var a = Item("a.mkv", One); var b = Item("b.mkv", Two);
        Assert.Equal(new[] { 3 }, b.Selection(C("remux-mp4")).Select(s => s.Index).ToArray());   // opus is left out of MP4
        a.Custom = new() { 1 };
        Assert.Equal(new[] { 1 }, a.Selection(C("remux-mkv")).Select(s => s.Index).ToArray());
        Assert.Equal(2, b.Selection(C("remux-mkv")).Count);
        b.Custom = new() { 0 };
        Assert.NotNull(b.Problem(C("remux-mp4")));
    }

    [Fact] public async Task AFailingJobDoesNotStopTheNextOne()
    {
        var q = Queue();
        q.AddRemuxBatch(new[] { Item("x.mkv", One), Item("y.mkv", One) }, C("remux-mkv"), _dir);
        q.Start(); await q.Idle.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(new[] { QueueStatus.Failed, QueueStatus.Failed }, q.Jobs.Select(j => j.Status).ToArray());
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact] public async Task RealFfmpegBatchRunsEveryGoodFileAndLeavesSourcesAlone()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;   // FFmpeg not installed
        string Make(string name, params string[] maps)
        {
            var path = Path.Combine(_dir, name);
            var psi = new ProcessStartInfo(engine.Location) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc=s=160x120:d=3", "-f", "lavfi", "-i", "sine=d=3" }
                .Concat(maps).Concat(new[] { "-c:v", "libx264", "-c:a", "aac", path })) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!; p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            return path;
        }
        var sources = new[] { Make("videofirst.mkv", "-map", "0", "-map", "1"), Make("broken.mkv", "-map", "0", "-map", "1"), Make("audiofirst.mkv", "-map", "1", "-map", "0") };
        var items = new List<RemuxBatchItem>();
        foreach (var s in sources) items.Add(new(s) { Probe = await engine.ProbeAsync(s, default) });
        File.WriteAllText(sources[1], "damaged after it was queued");
        var before = new FileInfo(sources[0]).Length;

        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => engine);
        Assert.Equal(3, q.AddRemuxBatch(items, C("remux-mp4"), _dir).Added);
        q.Start(); await q.Idle.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(new[] { QueueStatus.Completed, QueueStatus.Failed, QueueStatus.Completed }, q.Jobs.Select(j => j.Status).ToArray());
        var made = (await engine.ProbeAsync(q.Jobs[2].Output, default))!;
        Assert.Equal(new[] { MediaStreamType.Audio, MediaStreamType.Video }, made.Streams.Select(s => s.Type).ToArray());
        Assert.Equal(before, new FileInfo(sources[0]).Length);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }
}
