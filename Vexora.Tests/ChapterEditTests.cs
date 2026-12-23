using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class ChapterEditTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-chapters-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private const long S = 1_000_000_000;
    private static readonly long? Ten = 10 * S;
    private static MediaChapter C(long a, long b, string t = "x") => new(a * S, b * S, t);
    private static ConversionPreset F(string ext) => ChapterEditRules.FormatFor("a." + ext)!;

    [Fact] public void RejectsBadRanges()
    {
        Assert.Null(ChapterEditRules.Validate(new[] { C(1, 4) }, Ten));
        foreach (var bad in new[] { new[] { C(-1, 2) }, new[] { C(2, 2) }, new[] { C(3, 2) }, new[] { C(0, 11) }, new[] { C(10, 11) },
            new[] { C(0, 5), C(4, 8) }, new[] { C(5, 8), C(0, 2) }, new[] { C(0, 5), C(0, 5) } })
            Assert.NotNull(ChapterEditRules.Validate(bad, Ten));
    }

    [Fact] public void Mp4FamilyNeedsNoGaps()
    {
        var gaps = new[] { C(1, 3), C(5, 8) };
        Assert.NotNull(ChapterEditRules.Validate(gaps, Ten, F("mp4")));
        Assert.Null(ChapterEditRules.Validate(gaps, Ten, F("mkv")));
        Assert.NotNull(ChapterEditRules.Validate(ChapterEditRules.CloseGaps(gaps), Ten, F("mp4")));      // ends before the media does
        Assert.Null(ChapterEditRules.Validate(ChapterEditRules.CloseGaps(gaps, Ten), Ten, F("mp4")));
    }

    [Fact] public void AddRemoveAndMove()
    {
        var (one, _, e1) = ChapterEditRules.Add(Array.Empty<MediaChapter>(), 0, Ten);
        Assert.Null(e1);
        Assert.Equal(10 * S, one.Single().EndNs);
        var (two, i, _) = ChapterEditRules.Add(one, 4 * S, Ten);
        Assert.Equal(1, i);
        Assert.Equal(4 * S, two[0].EndNs);
        Assert.NotNull(ChapterEditRules.Add(two, 4 * S, Ten).Error);
        Assert.NotNull(ChapterEditRules.Add(two, 10 * S, Ten).Error);

        var list = new[] { C(0, 4, "a"), C(4, 10, "b") };
        var moved = ChapterEditRules.Move(list, 1, -1);
        Assert.Equal(C(0, 6, "b"), moved[0]);
        Assert.Equal(C(6, 10, "a"), moved[1]);
        Assert.Equal(C(0, 10, "b"), ChapterEditRules.Remove(list, 0, true).Single());
        Assert.Equal(C(4, 10, "b"), ChapterEditRules.Remove(list, 0, false).Single());
    }

    [Fact] public void TimesAndBlankNames()
    {
        Assert.True(ChapterEditRules.TryParseTime("01:02:03.004", out var ns));
        Assert.Equal("01:02:03.004", ChapterEditRules.FormatTime(ns));
        Assert.False(ChapterEditRules.TryParseTime("-1", out _));
        Assert.False(ChapterEditRules.TryParseTime("1.", out _));
        Assert.Equal("Chapter 1", ChapterEditRules.Named(new[] { C(0, 1, "  ") })[0].Title);
    }

    [Fact] public void FfmetadataRoundTripsAndRejectsMalformed()
    {
        var list = new[] { new MediaChapter(1, 2_000_001, "a=b;c#d\\e é"), C(3, 4, "[CHAPTER]") };
        var (read, error) = ChapterEditRules.Parse(ChapterEditRules.Export(list));
        Assert.Null(error);
        Assert.Equal(list, read!);
        foreach (var bad in new[] { "", "nonsense", ";FFMETADATA1\n", ";FFMETADATA1\n[CHAPTER]\nSTART=1\n",
            ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/0\nSTART=1\nEND=2\n", ";FFMETADATA1\nbroken\n" })
            Assert.NotNull(ChapterEditRules.Parse(bad).Error);
    }

    [Fact] public void UnsupportedContainers()
    {
        foreach (var name in new[] { "a.ogg", "a.opus", "a.flac", "a.wav", "a.ts", "a.avi" }) Assert.Null(ChapterEditRules.FormatFor(name));
    }

    [Fact] public void QueueSurvivesRestartAndBlocksDuplicates()
    {
        var src = Path.Combine(_dir, "film.mkv");
        File.WriteAllText(src, "x");
        var probe = new SourceProbe(true, false, 10, null, 10, "") { Streams = new[] { new MediaStreamInfo(0, MediaStreamType.Video, "h264") } };
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => null);
        var (job, error) = Q().AddChapters(src, probe, new[] { C(0, 5, "one") }, _dir);
        Assert.Null(error);
        Assert.Equal("film_chapters.mkv", Path.GetFileName(job!.Output));
        Assert.Equal("one", Q().Jobs.Single().Remux!.Chapters!.Wanted[0].Title);
        Assert.NotNull(Q().AddChapters(src, probe, new[] { C(0, 5, "one") }, _dir).Error);
    }

    private static async Task Make(FfmpegEngine engine, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(engine.Location);
        foreach (var a in new[] { "-v", "error", "-y", "-nostdin" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegWritesEditsAndRemovesChapters()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine
        string P(string name) => Path.Combine(_dir, name);
        await Make(engine, "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", P("art.jpg"));
        File.WriteAllText(P("font.ttf"), "not a real font");
        var av = new[] { "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=10", "-f", "lavfi", "-i", "sine=d=10" };
        async Task Video(string name, string vc, string ac) =>
            await Make(engine, av.Concat(new[] { "-c:v", vc, "-c:a", ac, "-metadata", "title=Keep", P(name) }).ToArray());
        async Task Covered(string name, string codec) =>
            await Make(engine, "-f", "lavfi", "-i", "sine=d=10", "-i", P("art.jpg"), "-map", "0", "-map", "1", "-c:a", codec, "-c:v", "copy",
                "-disposition:v", "attached_pic", "-metadata", "title=Keep", P(name));
        foreach (var name in new[] { "v.m4v", "v.mov" }) await Video(name, "mpeg4", "aac");
        await Video("v.webm", "libvpx", "libopus");
        // MP4 with cover art; MKV with an attached font and cover.
        await Make(engine, av.Concat(new[] { "-i", P("art.jpg"), "-map", "0", "-map", "1", "-map", "2", "-c:v", "mpeg4", "-c:a", "aac", "-c:v:1", "copy",
            "-disposition:v:1", "attached_pic", "-metadata", "title=Keep", P("v.mp4") }).ToArray());
        await Make(engine, av.Concat(new[] { "-c:v", "mpeg4", "-c:a", "aac", "-metadata", "title=Keep",
            "-attach", P("font.ttf"), "-metadata:s:2", "mimetype=application/x-truetype-font",
            "-attach", P("art.jpg"), "-metadata:s:3", "mimetype=image/jpeg", "-metadata:s:3", "filename=cover.jpg", P("v.mkv") }).ToArray());
        await Covered("a.m4a", "aac");
        await Covered("a.m4b", "aac");
        await Covered("a.mp3", "libmp3lame");
        await Make(engine, "-f", "lavfi", "-i", "sine=d=10", "-c:a", "aac", "-metadata", "title=Keep", P("a.mka"));

        async Task<string> Save(string source, IReadOnlyList<MediaChapter> wanted, string output)
        {
            var before = File.ReadAllBytes(source);
            var probe = (await engine.ProbeAsync(source, default))!;
            var format = ChapterEditRules.FormatFor(source)!;
            var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(),
                Chapters = new(probe.Chapters.ToArray(), wanted) };
            var result = await new ConversionService(engine).ConvertAsync(new(source, output, format) { Remux = settings }, null, default);
            Assert.True(result.State == ConversionState.Completed, Path.GetFileName(source) + ": " + result.Message);
            Assert.Equal(before, File.ReadAllBytes(source));
            return output;
        }

        var failures = new List<string>();      // report every format, not only the first that fails
        foreach (var name in new[] { "v.mp4", "v.m4v", "v.mov", "v.mkv", "v.webm", "a.m4a", "a.m4b", "a.mp3", "a.mka" })
        {
            try
            {
                var format = ChapterEditRules.FormatFor(name)!;
                var length = ChapterEditRules.DurationNs((await engine.ProbeAsync(P(name), default))!)!.Value;
                var end = ChapterEditRules.NeedsContiguous(format) ? length : 8 * S;
                var one = await Save(P(name), new[] { new MediaChapter(0, end, "Only = one; é") }, P("one_" + name));
                Assert.Single((await engine.ProbeAsync(one, default))!.Chapters);
                var total = ChapterEditRules.DurationNs((await engine.ProbeAsync(one, default))!)!.Value;
                var two = await Save(one, new[] { new MediaChapter(0, 3_250 * ChapterEditRules.Ms, "A"), new MediaChapter(3_250 * ChapterEditRules.Ms, total, "B") }, P("two_" + name));
                var made = (await engine.ProbeAsync(two, default))!;
                Assert.Equal(new[] { "A", "B" }, made.Chapters.Select(c => c.Title).ToArray());
                var none = await Save(two, Array.Empty<MediaChapter>(), P("none_" + name));
                Assert.Empty((await engine.ProbeAsync(none, default))!.Chapters);
            }
            catch (Exception ex) { failures.Add(name + ": " + ex.Message); }
        }
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }

    [Fact] public async Task CancellationLeavesNoTemporaryFiles()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        var source = Path.Combine(_dir, "a.mka");
        await Make(engine, "-f", "lavfi", "-i", "sine=d=3", "-c:a", "aac", source);
        var probe = (await engine.ProbeAsync(source, default))!;
        var format = F("mka");
        var settings = new RemuxSettings { Streams = probe.Streams.Select(RemuxStreamPick.From).ToArray(),
            Chapters = new(probe.Chapters.ToArray(), new[] { C(0, 2) }) };
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var result = await new ConversionService(engine).ConvertAsync(new(source, Path.Combine(_dir, "o.mka"), format) { Remux = settings }, null, cancel.Token);
        Assert.Equal(ConversionState.Cancelled, result.State);
        Assert.Single(Directory.GetFiles(_dir));
    }
}
