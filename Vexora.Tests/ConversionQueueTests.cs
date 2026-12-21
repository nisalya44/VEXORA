using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ConversionQueueTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxqueue").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class FakeEngine : IConversionEngine
    {
        public int Running, Peak, Probes;
        public List<string> Order = new();
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(
            new HashSet<string> { "libx264", "aac" }, new HashSet<string> { "mp4" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct)
        {
            Probes++;
            return Task.FromResult<SourceProbe?>(new SourceProbe(true, true, 10, 10, 10, ""));
        }
        public async Task<EngineResult> RunAsync(string source, string temp, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
        {
            Peak = Math.Max(Peak, Interlocked.Increment(ref Running));
            try
            {
                Order.Add(Path.GetFileNameWithoutExtension(source));
                Started.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(ct);
                await Task.Yield();
                File.WriteAllText(temp, "x");
                return new(!source.Contains("bad"), "boom");
            }
            finally { Interlocked.Decrement(ref Running); }
        }
    }

    private static readonly SourceProbe Both = new(true, true, 10, 10, 10, "");
    private static ConversionPreset Mp4 => ConversionPresets.All.First(p => p.Id == "mp4");
    private readonly FakeEngine _engine = new();
    private ConversionQueueService Queue(int limit = 200) => new(new ConversionQueueStore(_dir), () => _engine, _ => long.MaxValue, limit);
    private string Source(string name) { var p = Path.Combine(_dir, name + ".mkv"); File.WriteAllText(p, "s"); return p; }
    private void Add(ConversionQueueService q, params string[] names) => q.AddBatch(names.Select(n => (Source(n), (SourceProbe?)Both)), Mp4, _dir);
    private static QueueStatus[] States(ConversionQueueService q) => q.Jobs.Select(j => j.Status).ToArray();
    private static string Names(ConversionQueueService q) => string.Join(",", q.Jobs.Select(j => Path.GetFileNameWithoutExtension(j.Source)));
    private static Task Done(ConversionQueueService q) => q.Idle.WaitAsync(TimeSpan.FromSeconds(10));
    private TaskCompletionSource Hold() => _engine.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task Started => _engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact] public void BatchAddsAndRejectsDuplicatesAndUnsuitableFiles()
    {
        var q = Queue();
        Add(q, "a", "b");
        var r = q.AddBatch(new (string, SourceProbe?)[] { (Source("a"), Both), (Source("song"), Both with { HasVideo = false }), (Source("junk"), null) }, Mp4, _dir);
        Assert.Equal(0, r.Added);
        Assert.Equal(3, r.Rejected.Count);
        Assert.Equal(2, q.Jobs.Count);
    }

    [Fact] public void OutputNamesNeverCollide()
    {
        var q = Queue();
        File.WriteAllText(Path.Combine(_dir, "a_converted.mp4"), "keep");
        Add(q, "a");
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var twin = Path.Combine(other, "a.mkv"); File.WriteAllText(twin, "s");
        q.AddBatch(new[] { (twin, (SourceProbe?)Both) }, Mp4, _dir);
        Assert.Equal(new[] { "a_converted (2).mp4", "a_converted (3).mp4" }, q.Jobs.Select(j => Path.GetFileName(j.Output)).ToArray());
        Assert.NotNull(q.Add(new(twin, q.Jobs[0].Output, Mp4)).Error);
    }

    [Fact] public void PendingJobsMoveAndKeepTheirOrderAfterRestart()
    {
        var q = Queue();
        Add(q, "a", "b", "c");
        q.Move(q.Jobs[2].Id, -1);
        q.Move(q.Jobs[0].Id, -1);       // already first
        Assert.Equal("a,c,b", Names(q));
        var again = Queue();
        Assert.Equal("a,c,b", Names(again));
        Assert.Equal(2, ConversionQueueService.Position(again.Jobs, again.Jobs[1].Id));
        Assert.False(again.IsBusy);     // restored queues never start by themselves
    }

    [Fact] public async Task RunsSequentiallyAndContinuesAfterFailure()
    {
        var q = Queue();
        Add(q, "a", "bad", "c");
        q.Start();
        await Done(q);
        Assert.Equal(new[] { QueueStatus.Completed, QueueStatus.Failed, QueueStatus.Completed }, States(q));
        Assert.Equal(new[] { "a", "bad", "c" }, _engine.Order.ToArray());
        Assert.Equal(1, _engine.Peak);
    }

    [Fact] public async Task CancellingTheActiveJobGoesOnAndPendingCanBeCancelled()
    {
        var q = Queue();
        var hold = Hold();
        Add(q, "a", "b", "c");
        q.Start();
        await Started;
        q.Move(q.Jobs[0].Id, 1);                    // an active job cannot be moved
        q.Remove(new[] { q.Jobs[0].Id });           // or removed
        q.CancelPending(new[] { q.Jobs[2].Id });
        _engine.Hold = null;
        q.CancelActive();
        await Done(q);
        Assert.Equal(new[] { QueueStatus.Cancelled, QueueStatus.Completed, QueueStatus.Cancelled }, States(q));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact] public async Task PauseStopsAfterTheActiveJobAndStartResumes()
    {
        var q = Queue();
        var hold = Hold();
        Add(q, "a", "b");
        q.Start();
        await Started;
        q.Pause();
        hold.SetResult();
        await Done(q);
        Assert.Equal(new[] { QueueStatus.Completed, QueueStatus.Queued }, States(q));
        q.Start();
        await Done(q);
        Assert.Equal(new[] { QueueStatus.Completed, QueueStatus.Completed }, States(q));
    }

    [Fact] public async Task RunningOneJobLeavesTheRestQueued()
    {
        var q = Queue();
        Add(q, "a", "b");
        q.RunJob(q.Jobs[1].Id);
        await Done(q);
        Assert.Equal(new[] { QueueStatus.Queued, QueueStatus.Completed }, States(q));
    }

    [Fact] public async Task FailedJobsCanBeRetried()
    {
        var q = Queue();
        Add(q, "a");
        var source = q.Jobs[0].Source;
        File.Delete(source);
        q.Start(); await Done(q);
        Assert.Equal(QueueStatus.Failed, q.Jobs[0].Status);
        File.WriteAllText(source, "s");
        q.Retry(new[] { q.Jobs[0].Id });
        q.Start(); await Done(q);
        Assert.Equal(QueueStatus.Completed, q.Jobs[0].Status);
    }

    [Fact] public async Task ShutdownInterruptsTheActiveJobAndKeepsPendingOnes()
    {
        var q = Queue();
        Hold();
        Add(q, "a", "b");
        q.Start();
        await Started;
        q.Shutdown(TimeSpan.FromSeconds(10));
        var again = Queue();
        Assert.Equal(new[] { QueueStatus.Interrupted, QueueStatus.Queued }, States(again));
        again.Retry(new[] { again.Jobs[0].Id });
        Assert.Equal("b,a", Names(again));
    }

    [Fact] public void ACrashWhileRunningRestoresAsInterruptedAndBadEntriesAreSkipped()
    {
        var store = new ConversionQueueStore(_dir);
        var job = new ConversionJob { Id = "1", Source = "s", Output = "o", PresetId = "mp4", Status = QueueStatus.Running, Overwrite = true };
        store.Save(new[] { job, job, job with { Id = "2", Source = "", Status = QueueStatus.Queued } });
        var q = Queue();
        Assert.Equal(new[] { QueueStatus.Interrupted }, States(q));
        Assert.False(q.Jobs[0].Overwrite);
    }

    [Fact] public void ADamagedFileFallsBackToTheBackup()
    {
        var q = Queue();
        Add(q, "a");
        Add(q, "b");
        File.WriteAllText(Path.Combine(_dir, "conversion-queue.json"), "{ broken");
        Assert.Equal("a", Names(Queue()));
    }

    [Fact] public async Task UnknownAndUnsupportedPresetsFail()
    {
        var store = new ConversionQueueStore(_dir);
        var job = new ConversionJob { Source = Source("a"), Output = Path.Combine(_dir, "o.mp4"), PresetId = "gone" };
        store.Save(new[] { job, job with { Id = "2", Output = Path.Combine(_dir, "o.mp3"), PresetId = "mp3" } });
        var q = Queue();
        q.Start(); await Done(q);
        Assert.Equal(new[] { QueueStatus.Failed, QueueStatus.Failed }, States(q));
    }

    [Fact] public async Task MissingFfmpegKeepsJobsQueued()
    {
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => null);
        Add(q, "a");
        q.Start(); await Done(q);
        Assert.Equal(new[] { QueueStatus.Queued }, States(q));
        Assert.NotEmpty(q.Notice);
    }

    [Fact] public async Task HistoryIsTrimmedAndCanBeCleared()
    {
        var q = Queue(limit: 2);
        Add(q, "a", "b", "c");
        q.Start(); await Done(q);
        Assert.Equal("b,c", Names(q));
        q.ClearCompleted();
        Assert.Empty(q.Jobs);
    }

    [Fact] public async Task ReviewedProbesAreReused()
    {
        var engine = new ProbeCache().Wrap(_engine);
        var source = Source("a");
        await engine.ProbeAsync(source, default);
        await engine.ProbeAsync(source, default);
        Assert.Equal(1, _engine.Probes);
    }
}
