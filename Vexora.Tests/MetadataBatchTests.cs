using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class MetadataBatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxbatch").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly MediaStreamInfo A = new(0, MediaStreamType.Audio, "aac");
    private static SourceProbe Song(string title) => new(false, true, null, 3, 3, "")
    { Streams = new[] { A }, Tags = new Dictionary<string, string> { ["title"] = title, ["artist"] = "Old" } };

    private string File_(string name) { var p = Path.Combine(_dir, name); File.WriteAllText(p, "s"); return p; }
    private MetadataBatchItem Item(string name, string title = "T") => new(File_(name)) { Probe = Song(title) };
    private static Dictionary<string, string> Common(string key, string value) => new() { [key] = value };
    private ConversionQueueService Queue(IConversionEngine? engine = null) => new(new ConversionQueueStore(_dir), () => engine, _ => long.MaxValue);

    [Fact] public void OverridesWinAndUnchangedFieldsAreNotSent()
    {
        var item = Item("a.m4a");
        var common = new Dictionary<string, string> { ["artist"] = "New", ["album"] = "Al" };
        Assert.Equal(new[] { "album", "artist" }, item.Plan(common).Edits.Keys.Order().ToArray());

        item.Overrides["artist"] = null;          // keep original
        item.Overrides["album"] = "Mine";
        item.Overrides["title"] = "";             // clear
        var edits = item.Plan(common).Edits;
        Assert.Equal(new[] { "album", "title" }, edits.Keys.Order().ToArray());
        Assert.Equal("Mine", edits["album"]);
        Assert.Equal("", edits["title"]);
        Assert.NotNull(Item("b.m4a").Plan(Common("artist", "Old")).Problem);    // already has that value
    }

    [Fact] public void FormatLimitsSkipOnlyTheUnsupportedField()
    {
        var plan = Item("a.mov").Plan(new Dictionary<string, string> { ["album_artist"] = "X", ["album"] = "Al" });
        Assert.Null(plan.Problem);
        Assert.Equal(new[] { "album" }, plan.Edits.Keys.ToArray());
        Assert.Equal(new[] { "Album artist" }, plan.Skipped.ToArray());
    }

    [Fact] public void BadFilesAreReportedAndTheRestAreQueuedAndPersisted()
    {
        var items = new[]
        {
            Item("one.m4a"), new MetadataBatchItem(File_("broken.m4a")) { ProbeError = "Could not be read as media." },
            Item("movie.avi"), Item("two.mp3"),
        };
        var (added, rejected) = Queue().AddMetadataBatch(items, Common("album", "Al"), _dir);
        Assert.Equal(2, added.Count);
        Assert.Equal(2, rejected.Count);

        var jobs = Queue().Jobs;          // a new service reads the saved file
        Assert.Equal(new[] { "one_tagged.m4a", "two_tagged.mp3" }, jobs.Select(j => Path.GetFileName(j.Output)).ToArray());
        Assert.True(jobs.All(j => j.Remux!.TagEdits!["album"] == "Al" && j.Status == QueueStatus.Queued));
    }

    [Fact] public void SameNamesGetSeparateOutputsAndInvalidValuesQueueNothing()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;
        File.WriteAllText(Path.Combine(sub, "one.m4a"), "s");
        var items = new[] { Item("one.m4a"), new MetadataBatchItem(Path.Combine(sub, "one.m4a")) { Probe = Song("T") } };
        var q = Queue();
        Assert.Empty(q.AddMetadataBatch(items, Common("date", "yesterday"), _dir).Added);
        var outputs = q.AddMetadataBatch(items, Common("album", "Al"), _dir).Added.Select(j => Path.GetFileName(j.Output)).ToArray();
        Assert.Equal(new[] { "one_tagged.m4a", "one_tagged (2).m4a" }, outputs);
    }

    private sealed class FailsFor(string name) : IConversionEngine
    {
        private string _title = "T";
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string> { "ipod" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) =>
            Task.FromResult<SourceProbe?>(Song(path.EndsWith(".vxpart") ? _title : "T"));
        public Task<EngineResult> RunAsync(string source, string temp, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        {
            if (Path.GetFileName(source) == name) return Task.FromResult(new EngineResult(false, "boom"));
            _title = p.Remux!.Edit!.Edits["title"];
            File.WriteAllText(temp, "x");
            return Task.FromResult(new EngineResult(true, ""));
        }
    }

    [Fact] public async Task AFailedJobDoesNotStopTheOthersAndOtherJobsStayPending()
    {
        var q = Queue(new FailsFor("bad.m4a"));
        var other = q.AddMetadata(File_("other.m4a"), Song("T"), Common("title", "Later"), _dir).Job!;
        var added = q.AddMetadataBatch(new[] { Item("bad.m4a"), Item("good.m4a") }, Common("title", "New"), _dir).Added;
        q.RunJobs(added.Select(j => j.Id));
        await q.Idle;
        Assert.Equal(QueueStatus.Failed, q.Find(added[0].Id)!.Status);
        Assert.Equal(QueueStatus.Completed, q.Find(added[1].Id)!.Status);
        Assert.Equal(QueueStatus.Queued, q.Find(other.Id)!.Status);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact] public async Task RealFfmpegEditsAMixedBatch()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine

        var items = new List<MetadataBatchItem>();
        foreach (var (name, codec) in new[] { ("a.mp3", "libmp3lame"), ("b.flac", "flac"), ("c.mov", "aac") })
        {
            var path = Path.Combine(_dir, name);
            var psi = new System.Diagnostics.ProcessStartInfo(engine.Location);
            foreach (var a in new[] { "-v", "error", "-nostdin", "-f", "lavfi", "-i", "sine=d=2", "-c:a", codec, "-metadata", "title=" + name, path }) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            await p.WaitForExitAsync();
            Assert.Equal(0, p.ExitCode);
            items.Add(new(path) { Probe = await engine.ProbeAsync(path, default) });
        }
        var originals = items.Select(i => File.ReadAllBytes(i.Source)).ToList();
        items[1].Overrides["album"] = "Own album";

        var q = Queue(engine);
        var (added, rejected) = q.AddMetadataBatch(items, new Dictionary<string, string> { ["album"] = "Al", ["track"] = "2" }, _dir);
        Assert.Empty(rejected);
        q.RunJobs(added.Select(j => j.Id));
        await q.Idle;

        for (int i = 0; i < items.Count; i++)
        {
            var job = q.Find(added[i].Id)!;
            Assert.True(job.Status == QueueStatus.Completed, items[i].Source + ": " + job.Message);
            var made = MetadataRules.Read((await engine.ProbeAsync(job.Output, default))!, Path.GetExtension(job.Output));
            Assert.Equal(i == 1 ? "Own album" : "Al", made["album"]);
            Assert.Equal(Path.GetFileName(items[i].Source), made["title"]);     // untouched field
            Assert.Equal(originals[i], File.ReadAllBytes(items[i].Source));
        }
    }
}
