using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ArtworkBatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx artbatch % ").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string P(string name) => Path.Combine(_dir, name);
    private static readonly MediaStreamInfo A = new(0, MediaStreamType.Audio, "aac");
    private static MediaStreamInfo Art(int i) => new(i, MediaStreamType.AttachedPicture, "mjpeg");
    private static SourceProbe Probe(params MediaStreamInfo[] pictures) =>
        new(false, true, null, 3, 3, "") { Streams = pictures.Prepend(A).ToArray() };

    private ArtworkBatchItem Item(string name, SourceProbe probe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(P(name))!);
        File.WriteAllText(P(name), "source");
        return new(P(name)) { Probe = probe };
    }

    private ArtworkChoice Image(string name)
    {
        // Enough of a PNG header for the rules; these tests never decode it.
        var data = new byte[] { 0x89, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2 };
        File.WriteAllBytes(P(name), data);
        return new(P(name), ArtworkRules.ReadImage(P(name)).Image!);
    }

    private ConversionQueueService Queue() => new(new ConversionQueueStore(_dir), () => null);

    [Fact] public void PlansOperationsOverridesAndSelectedPicture()
    {
        var image = Image("a.png");
        var bare = Item("bare.mp3", Probe());
        var one = Item("one.mp3", Probe(Art(1)));
        var two = Item("two.mp3", Probe(Art(1), Art(2)));

        Assert.Equal(ArtworkAction.Add, bare.Plan(ArtworkBatchOperation.Add, image).Edit!.Action);
        Assert.NotNull(one.Plan(ArtworkBatchOperation.Add, image).Problem);
        Assert.NotNull(bare.Plan(ArtworkBatchOperation.Replace, image).Problem);
        Assert.NotNull(bare.Plan(ArtworkBatchOperation.Remove, null).Problem);
        Assert.NotNull(bare.Plan(ArtworkBatchOperation.Add, null).Problem);
        Assert.Equal(1, one.Plan(ArtworkBatchOperation.Replace, image).Edit!.Target);
        Assert.NotNull(two.Plan(ArtworkBatchOperation.Remove, null).Problem);      // never guesses
        two.Target = 2;
        Assert.Equal(2, two.Plan(ArtworkBatchOperation.Remove, null).Edit!.Target);

        one.Override = ArtworkBatchOperation.Keep;
        var kept = one.Plan(ArtworkBatchOperation.Remove, null);
        Assert.Null(kept.Edit);
        Assert.Null(kept.Problem);

        bare.OwnImage = Image("own.png");
        Assert.Equal(P("own.png"), bare.Plan(ArtworkBatchOperation.Add, image).Edit!.Image);
    }

    [Fact] public void RespectsFormatRestrictions()
    {
        var image = Image("a.png");
        foreach (var name in new[] { "a.mov", "a.webm", "a.wav", "a.avi" })
            Assert.NotNull(Item(name, Probe()).Plan(ArtworkBatchOperation.Add, image).Problem);
        foreach (var name in new[] { "a.ogg", "a.opus" })
        {
            Assert.NotNull(Item(name, Probe()).Plan(ArtworkBatchOperation.Add, image).Problem);
            Assert.Null(Item(name, Probe(Art(1))).Plan(ArtworkBatchOperation.Remove, null).Problem);
            var two = Item(name, Probe(Art(1), Art(2)));
            two.Target = 1;
            Assert.NotNull(two.Plan(ArtworkBatchOperation.Remove, null).Problem);
        }
        var data = Probe() with { Streams = new[] { A, new MediaStreamInfo(1, MediaStreamType.Data, "bin_data") } };
        Assert.NotNull(Item("d.mp4", data).Plan(ArtworkBatchOperation.Add, image).Problem);
    }

    [Fact] public void QueuesIndependentJobsAndSurvivesRestart()
    {
        var image = Image("a.png");
        var keep = Item("keep.mp3", Probe());
        keep.Override = ArtworkBatchOperation.Keep;
        var items = new[] { Item(Path.Combine("x", "song.mp3"), Probe()), Item(Path.Combine("y", "song.mp3"), Probe()),
            Item("bad.wav", Probe()), keep };

        var q = Queue();
        var (added, rejected) = q.AddArtworkBatch(items, ArtworkBatchOperation.Add, image, _dir);
        Assert.Equal(new[] { "song_cover.mp3", "song_cover (2).mp3" }, added.Select(j => Path.GetFileName(j.Output)));
        Assert.Equal(P("bad.wav"), Assert.Single(rejected).Source);
        Assert.Empty(q.AddArtworkBatch(items[..2], ArtworkBatchOperation.Add, image, _dir).Added);   // no duplicate jobs

        var restored = Queue().Jobs;
        Assert.Equal(2, restored.Count);
        Assert.All(restored, j => Assert.Equal(QueueStatus.Queued, j.Status));
        Assert.Equal("source", File.ReadAllText(items[0].Source));
    }

    [Fact] public void RejectsAnImageChangedAfterItWasChosen()
    {
        var image = Image("a.png");
        File.AppendAllText(image.Path, "changed");
        var result = Queue().AddArtworkBatch(new[] { Item("a.mp3", Probe()) }, ArtworkBatchOperation.Add, image, _dir);
        Assert.Empty(result.Added);
        Assert.Single(result.Rejected);
    }

    private static async Task Ffmpeg(FfmpegEngine engine, params string[] args)
    {
        var psi = new ProcessStartInfo(engine.Location);
        foreach (var a in new[] { "-v", "error", "-y", "-nostdin" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    private static async Task<string> StreamHashes(FfmpegEngine engine, string file, string output)
    {
        await Ffmpeg(engine, "-i", file, "-map", "0:V?", "-map", "0:a?", "-map", "0:s?", "-c", "copy", "-f", "streamhash", output);
        return File.ReadAllText(output);
    }

    [Fact] public async Task RealFfmpegBatchAddReplaceRemoveWithOneFailure()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine

        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=red:s=64x48", "-frames:v", "1", "-f", "mjpeg", P("one.jpg"));
        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=blue:s=80x80", "-frames:v", "1", "-c:v", "png", "-f", "rawvideo", P("two.png"));
        File.WriteAllText(P("meta.txt"), ";FFMETADATA1\ntitle=Keep me\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=one\n");
        var names = new[] { "a.mp3", "b.flac", "c.m4a", "d.mka" };
        foreach (var (name, codec) in names.Zip(new[] { "libmp3lame", "flac", "aac", "aac" }))
            await Ffmpeg(engine, "-f", "lavfi", "-i", "sine=d=2", "-i", P("meta.txt"), "-map_metadata", "1", "-map_chapters", "1", "-c:a", codec, P(name));

        ArtworkChoice Choice(string n) => new(P(n), ArtworkRules.ReadImage(P(n)).Image!);
        async Task<ArtworkBatchItem> Read(string path) => new(path) { Probe = await engine.ProbeAsync(path, default) };
        var q = new ConversionQueueService(new ConversionQueueStore(Directory.CreateDirectory(P("q")).FullName), () => engine);

        async Task<string[]> Run(string[] sources, ArtworkBatchOperation op, ArtworkChoice? image, string folder, bool breakFirst = false)
        {
            var items = new List<ArtworkBatchItem>();
            foreach (var s in sources) items.Add(await Read(s));
            var before = sources.Select(File.ReadAllBytes).ToList();
            var (added, rejected) = q.AddArtworkBatch(items, op, image, Directory.CreateDirectory(P(folder)).FullName);
            Assert.Empty(rejected);
            if (breakFirst) File.WriteAllText(sources[0], "not media");
            q.RunJobs(added.Select(j => j.Id));
            await q.Idle;
            var jobs = added.Select(j => q.Find(j.Id)!).ToList();
            for (int i = breakFirst ? 1 : 0; i < jobs.Count; i++)
            {
                Assert.True(jobs[i].Status == QueueStatus.Completed, jobs[i].Message);
                Assert.Equal(before[i], File.ReadAllBytes(sources[i]));
                Assert.Equal(await StreamHashes(engine, sources[i], P("before.hash")), await StreamHashes(engine, jobs[i].Output, P("after.hash")));
                var probe = (await engine.ProbeAsync(jobs[i].Output, default))!;
                Assert.Equal("Keep me", MetadataRules.Read(probe, Path.GetExtension(jobs[i].Output))["title"]);
                Assert.Equal(op == ArtworkBatchOperation.Remove ? 0 : 1, ArtworkRules.Pictures(probe).Count);
            }
            if (breakFirst) Assert.Equal(QueueStatus.Failed, jobs[0].Status);
            return jobs.Select(j => j.Output).ToArray();
        }

        var added = await Run(names.Select(P).ToArray(), ArtworkBatchOperation.Add, Choice("one.jpg"), "added");
        var replaced = await Run(added, ArtworkBatchOperation.Replace, Choice("two.png"), "replaced");
        await Run(replaced, ArtworkBatchOperation.Remove, null, "removed");
        await Run(added, ArtworkBatchOperation.Remove, null, "partial", breakFirst: true);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*", SearchOption.AllDirectories));
    }
}
