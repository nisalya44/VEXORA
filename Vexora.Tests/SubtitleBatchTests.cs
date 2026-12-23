using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class SubtitleBatchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-subbatch-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private static MediaStreamInfo Sub(int i, string codec = "subrip", bool isDefault = false) =>
        new(i, MediaStreamType.Subtitle, codec) { Language = "eng", IsDefault = isDefault, Dispositions = isDefault ? new[] { "default" } : Array.Empty<string>() };
    private static SubtitleBatchItem Item(string name, params MediaStreamInfo[] subs) => new(Path.GetFullPath(name))
    {
        Probe = new(true, true, 3, 3, 3, "", false)
        {
            Streams = new[] { new MediaStreamInfo(0, MediaStreamType.Video, "h264") { Seconds = 3 }, new MediaStreamInfo(1, MediaStreamType.Audio, "aac") { Seconds = 3 } }.Concat(subs).ToArray(),
        },
    };
    private static ExternalSubtitle File_(string codec, bool isDefault = false) => new(Path.GetFullPath("s.srt"), 1, "00", codec, "sin", "", isDefault, false);

    [Fact] public void SharedDefaultMovesAndIncompatibleFilesAreReported()
    {
        var shared = File_("subrip", true);
        var mkv = Item("a.mkv", Sub(2, isDefault: true)).Plan(SubtitleBatchOperation.AddShared, shared);
        Assert.Null(mkv.Problem);
        Assert.False(mkv.Edit!.Changes.Single().Default);
        Assert.NotNull(Item("a.webm").Plan(SubtitleBatchOperation.AddShared, shared).Problem);
        Assert.NotNull(Item("a.mp4").Plan(SubtitleBatchOperation.AddShared, shared).Problem);
        Assert.NotNull(Item("a.ts").Plan(SubtitleBatchOperation.RemoveAll, null).Problem);
        Assert.NotNull(Item("a.mkv").Plan(SubtitleBatchOperation.AddShared, null).Problem);
    }

    [Fact] public void OverridesStayPerFile()
    {
        var one = Item("a.mkv", Sub(2), Sub(3));
        var two = Item("b.mkv", Sub(5));
        Assert.Equal(new[] { 2, 3 }, one.Plan(SubtitleBatchOperation.RemoveAll, null).Edit!.Remove.ToArray());
        Assert.Equal(new[] { 5 }, two.Plan(SubtitleBatchOperation.RemoveAll, null).Edit!.Remove.ToArray());
        two.Override = SubtitleBatchOperation.Keep;
        Assert.Null(two.Plan(SubtitleBatchOperation.RemoveAll, null).Edit);
        Assert.Null(Item("c.mkv").Plan(SubtitleBatchOperation.RemoveAll, null).Edit);      // nothing to remove

        var rows = one.Drafts(one.Wanted(SubtitleBatchOperation.Keep, null)).ToList();
        rows[0] = rows[0] with { Remove = true };
        rows[1] = rows[1] with { Title = "Full", Forced = true };
        one.Edited = one.FromDrafts(rows, null);
        one.Override = SubtitleBatchOperation.Edit;
        var edit = one.Plan(SubtitleBatchOperation.Keep, null).Edit!;
        Assert.Equal(new[] { 2 }, edit.Remove.ToArray());
        Assert.Equal(3, edit.Changes.Single().Index);
        Assert.Null(two.Edited);

        two.Override = SubtitleBatchOperation.Import;
        Assert.NotNull(two.Plan(SubtitleBatchOperation.Keep, null).Problem);
        two.Own = File_("ass");
        Assert.Equal("ass", two.Plan(SubtitleBatchOperation.Keep, null).Edit!.Add!.Codec);
    }

    [Fact] public void Mp4NeedsADefaultTrack()
    {
        var item = Item("a.mp4", Sub(2, "mov_text", true), Sub(3, "mov_text"));
        item.Edited = new(new[] { 2 }, Array.Empty<SubtitleTrackChange>(), null);
        Assert.NotNull(item.Plan(SubtitleBatchOperation.Edit, null).Problem);
        Assert.Null(item.Plan(SubtitleBatchOperation.RemoveAll, null).Problem);
    }

    private static async Task Make(FfmpegEngine engine, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(engine.Location) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegRunsIndependentJobs()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine
        string P(string name) => Path.Combine(_dir, name);
        File.WriteAllText(P("s.vtt"), "WEBVTT\n\n00:00:00.500 --> 00:00:01.000\nආයුබෝවන්\n\n00:00:01.500 --> 00:00:02.000\nb\n");
        var av = new[] { "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=3", "-f", "lavfi", "-i", "sine=d=3" };
        await Make(engine, av.Concat(new[] { "-c:v", "mpeg4", "-c:a", "aac", "-metadata", "title=Keep", P("a.mkv") }).ToArray());
        await Make(engine, "-i", P("a.mkv"), "-i", P("s.vtt"), "-map", "0", "-map", "1", "-c", "copy", "-disposition:s:0", "default", "-default_mode", "passthrough", P("b.mkv"));
        await Make(engine, av.Concat(new[] { "-c:v", "libvpx", "-c:a", "libopus", P("c.webm") }).ToArray());
        await Make(engine, av.Concat(new[] { "-c:v", "mpeg4", "-c:a", "aac", P("d.mp4") }).ToArray());
        File.Copy(P("a.mkv"), P("later-changed.mkv"));

        async Task<SubtitleBatchItem> Read(string name) => new(P(name)) { Probe = await engine.ProbeAsync(P(name), default) };
        var items = new List<SubtitleBatchItem>();
        foreach (var n in new[] { "a.mkv", "b.mkv", "c.webm", "d.mp4", "later-changed.mkv" }) items.Add(await Read(n));
        var shared = (await SubtitleRules.InspectAsync(engine, P("s.vtt"), default)).File! with { Language = "sin", Default = true };
        var originals = new[] { "a.mkv", "b.mkv", "c.webm", "d.mp4" }.ToDictionary(n => n, n => File.ReadAllBytes(P(n)));
        File.WriteAllText(P("a_subtitles.mkv"), "taken");

        var store = new ConversionQueueStore(_dir);
        var queue = new ConversionQueueService(store, () => engine);
        var (added, rejected) = queue.AddSubtitleBatch(items, SubtitleBatchOperation.AddShared, shared, _dir);
        Assert.Equal(4, added.Count);
        Assert.EndsWith("d.mp4", rejected.Single().Source);
        Assert.EndsWith("a_subtitles (2).mkv", added[0].Output);
        Assert.Equal(0, queue.AddSubtitleBatch(items, SubtitleBatchOperation.AddShared, shared, _dir).Added.Count);      // duplicates
        Assert.Equal(4, new ConversionQueueService(store, () => null).Jobs.Count);                                        // survives a restart

        File.AppendAllText(P("later-changed.mkv"), "x");
        await Make(engine, "-i", P("a.mkv"), "-map", "0:v", "-c", "copy", P("later-changed.mkv"));      // audio gone since queueing
        queue.Start();
        await queue.Idle;
        foreach (var job in added.Take(3))
        {
            var done = queue.Find(job.Id)!;
            Assert.True(done.Status == QueueStatus.Completed, job.Source + ": " + done.Message);
            var subs = (await engine.ProbeAsync(job.Output, default))!.Streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
            Assert.Equal("sin", subs.Single(s => s.IsDefault).Language);
        }
        Assert.Equal(QueueStatus.Failed, queue.Find(added[3].Id)!.Status);
        Assert.False(File.Exists(added[3].Output));
        foreach (var (name, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(P(name)));

        // A different external file for each source.
        File.WriteAllText(P("own.srt"), "1\n00:00:00,500 --> 00:00:01,000\na\n");
        await Make(engine, "-i", P("own.srt"), P("own.ass"));
        var pair = new[] { await Read("a.mkv"), await Read("b.mkv") };
        pair[0].Own = (await SubtitleRules.InspectAsync(engine, P("own.srt"), default)).File;
        pair[1].Own = (await SubtitleRules.InspectAsync(engine, P("own.ass"), default)).File;
        foreach (var item in pair) item.Override = SubtitleBatchOperation.Import;
        var own = queue.AddSubtitleBatch(pair, SubtitleBatchOperation.Keep, null, _dir).Added;
        queue.Start();
        await queue.Idle;
        foreach (var (job, codec) in own.Zip(new[] { "subrip", "ass" }))
        {
            Assert.True(queue.Find(job.Id)!.Status == QueueStatus.Completed, queue.Find(job.Id)!.Message);
            Assert.Equal(codec, (await engine.ProbeAsync(job.Output, default))!.Streams.Last(s => s.Type == MediaStreamType.Subtitle).Codec);
        }

        // The shared file changing after selection rejects each file that would use it, not the others.
        File.AppendAllText(P("s.vtt"), "\n00:00:02.500 --> 00:00:02.800\nc\n");
        items[1].Override = SubtitleBatchOperation.RemoveAll;
        var again = queue.AddSubtitleBatch(items.Take(2), SubtitleBatchOperation.AddShared, shared, _dir);
        Assert.Single(again.Added);
        Assert.Contains("changed", again.Rejected.Single().Reason);
        queue.Cancel(again.Added[0].Id);
        Assert.Equal(QueueStatus.Cancelled, queue.Find(again.Added[0].Id)!.Status);
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }
}
