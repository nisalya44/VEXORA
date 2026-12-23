using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public sealed class ChapterBatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx chapbatch % ").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private const long S = 1_000_000_000;
    private string P(string name) => Path.Combine(_dir, name);
    private static MediaChapter C(long a, long b, string t = "x") => new(a * S, b * S, t);
    private static SourceProbe Probe(double seconds, params MediaChapter[] chapters) => new(false, true, null, seconds, seconds, "")
    { Streams = new[] { new MediaStreamInfo(0, MediaStreamType.Audio, "aac") }, Chapters = chapters, ChapterCount = chapters.Length };

    private ChapterBatchItem Item(string name, SourceProbe probe)
    {
        File.WriteAllText(P(name), "source");
        return new(P(name)) { Probe = probe };
    }

    private ConversionQueueService Queue() => new(new ConversionQueueStore(_dir), () => null);

    [Fact] public void SharedTemplateIsCheckedAgainstEachFile()
    {
        var template = new[] { C(0, 4, "a"), C(4, 10, "b") };
        Assert.Equal(template, Item("ten.mp4", Probe(10)).Plan(ChapterBatchOperation.Replace, template).Wanted!);
        Assert.NotNull(Item("short.mkv", Probe(8)).Plan(ChapterBatchOperation.Replace, template).Problem);     // never shortened
        Assert.NotNull(Item("long.mp4", Probe(20)).Plan(ChapterBatchOperation.Replace, template).Problem);     // never stretched
        Assert.Null(Item("long.mkv", Probe(20)).Plan(ChapterBatchOperation.Replace, template).Problem);
        Assert.NotNull(Item("none.mkv", Probe(10)).Plan(ChapterBatchOperation.Replace, null).Problem);
        foreach (var name in new[] { "a.ogg", "a.flac", "a.wav", "a.avi" })
            Assert.NotNull(Item(name, Probe(10)).Plan(ChapterBatchOperation.Replace, template).Problem);
        Assert.NotNull(Item("data.mp4", Probe(10) with { Streams = new[] { new MediaStreamInfo(0, MediaStreamType.Data, "bin_data") } })
            .Plan(ChapterBatchOperation.Replace, template).Problem);
    }

    [Fact] public void OverridesStayIndependent()
    {
        var shared = new[] { C(0, 10, "shared") };
        var zero = Item("zero.mkv", Probe(10));
        var one = Item("one.mkv", Probe(10, C(0, 10, "old")));
        var many = Item("many.mkv", Probe(10, C(0, 3, "a"), C(3, 10, "b")));

        foreach (var item in new[] { zero, one, many }) Assert.Null(item.Plan(ChapterBatchOperation.Keep, shared).Wanted);
        Assert.Null(zero.Plan(ChapterBatchOperation.Remove, null).Wanted);        // nothing to remove
        Assert.Empty(many.Plan(ChapterBatchOperation.Remove, null).Wanted!);

        one.Override = ChapterBatchOperation.Keep;
        Assert.Null(one.Plan(ChapterBatchOperation.Remove, null).Wanted);
        many.Override = ChapterBatchOperation.Edit;
        many.Edited = ChapterEditRules.Move(many.Original, 1, -1);
        Assert.Equal(new[] { "b", "a" }, many.Plan(ChapterBatchOperation.Replace, shared).Wanted!.Select(c => c.Title).ToArray());
        Assert.Equal("a", many.Original[0].Title);
        zero.Override = ChapterBatchOperation.Import;
        Assert.NotNull(zero.Plan(ChapterBatchOperation.Replace, shared).Problem);
        zero.Imported = new[] { C(0, 5, "own") };
        Assert.Equal("own", zero.Plan(ChapterBatchOperation.Replace, shared).Wanted!.Single().Title);
    }

    [Fact] public void ReadsTemplatesAndRejectsBadOnes()
    {
        File.WriteAllText(P("good.ffmeta"), ChapterEditRules.Export(new[] { C(0, 5, "a") }));
        Assert.Single(ChapterBatchItem.Read(P("good.ffmeta")).Chapters!);
        foreach (var bad in new[] { "nonsense", ";FFMETADATA1\n", ";FFMETADATA1\n[CHAPTER]\nSTART=5\nEND=1\n", ";FFMETADATA1\n" + new string('#', 1_100_000) })
        {
            File.WriteAllText(P("bad.ffmeta"), bad);
            var (chapters, error) = ChapterBatchItem.Read(P("bad.ffmeta"));
            Assert.Null(chapters);
            Assert.NotNull(error);
        }
        Assert.NotNull(ChapterBatchItem.Read(P("missing.ffmeta")).Error);
    }

    [Fact] public void QueuesIndependentJobsAndSurvivesRestart()
    {
        var shared = new[] { C(0, 10, "new") };
        var items = new[] { Item("a.mkv", Probe(10)), Item("b.mp3", Probe(10)), Item("short.mkv", Probe(5)),
            Item("same.mkv", Probe(10, C(0, 10, "new"))), Item("a.mp4", Probe(10)) };
        File.WriteAllText(P("a_chapters.mkv"), "taken");

        var (added, rejected) = Queue().AddChapterBatch(items, ChapterBatchOperation.Replace, shared, _dir);
        Assert.Equal(3, added.Count);
        Assert.Equal(P("short.mkv"), rejected.Single().Source);
        Assert.Equal("a_chapters (2).mkv", Path.GetFileName(added[0].Output));
        Assert.Equal(3, added.Select(j => j.Output).Distinct().Count());

        var restored = Queue();
        Assert.Equal(3, restored.Jobs.Count);
        Assert.All(restored.Jobs, j => Assert.Equal("new", j.Remux!.Chapters!.Wanted.Single().Title));
        var again = restored.AddChapterBatch(items, ChapterBatchOperation.Replace, shared, _dir);
        Assert.Empty(again.Added);
        Assert.Equal(4, again.Rejected.Count);
        foreach (var item in items) Assert.Equal("source", File.ReadAllText(item.Source));
    }

    private static async Task Make(FfmpegEngine engine, params string[] args)
    {
        var psi = new ProcessStartInfo(engine.Location);
        foreach (var a in new[] { "-v", "error", "-y", "-nostdin" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegRunsTheBatchAndOneFailureDoesNotStopTheRest()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine
        await Make(engine, "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", P("art.jpg"));
        File.WriteAllText(P("font.ttf"), "not a real font");
        File.WriteAllText(P("sub.srt"), "1\n00:00:01,000 --> 00:00:02,000\nhello\n");
        await Make(engine, "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=6", "-f", "lavfi", "-i", "sine=d=6", "-i", P("sub.srt"),
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "mpeg4", "-c:a", "aac", "-c:s", "srt", "-metadata", "title=Keep",
            "-attach", P("font.ttf"), "-metadata:s:3", "mimetype=application/x-truetype-font", P("film.mkv"));
        await Make(engine, "-f", "lavfi", "-i", "sine=d=6", "-i", P("art.jpg"), "-map", "0", "-map", "1", "-c:a", "libmp3lame", "-c:v", "copy",
            "-disposition:v", "attached_pic", "-metadata", "title=Keep", P("song.mp3"));
        await Make(engine, "-f", "lavfi", "-i", "sine=d=6", "-c:a", "aac", P("gone.mka"));

        var items = new List<ChapterBatchItem>();
        foreach (var name in new[] { "film.mkv", "gone.mka", "song.mp3" })
            items.Add(new(P(name)) { Probe = await engine.ProbeAsync(P(name), default) });
        var before = items.ToDictionary(i => i.Source, i => File.ReadAllBytes(i.Source));

        var queue = new ConversionQueueService(new ConversionQueueStore(_dir), () => engine);
        var (added, rejected) = queue.AddChapterBatch(items, ChapterBatchOperation.Replace, new[] { C(0, 2, "one"), C(2, 5, "two") }, _dir);
        Assert.Empty(rejected);
        File.Move(P("gone.mka"), P("moved.mka"));     // this job must fail on its own
        queue.Start();
        await queue.Idle;

        var jobs = queue.Jobs;
        Assert.Equal(new[] { QueueStatus.Completed, QueueStatus.Failed, QueueStatus.Completed }, jobs.Select(j => j.Status).ToArray());
        foreach (var job in new[] { jobs[0], jobs[2] })
        {
            var source = (await engine.ProbeAsync(job.Source, default))!;
            var made = (await engine.ProbeAsync(job.Output, default))!;
            Assert.Equal(new[] { "one", "two" }, made.Chapters.Select(c => c.Title).ToArray());
            Assert.Equal(source.Streams.Select(s => s.Codec).ToArray(), made.Streams.Select(s => s.Codec).ToArray());
            Assert.Equal(before[job.Source], File.ReadAllBytes(job.Source));
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }
}
