using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class SubtitleTrackTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-subs-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private static ConversionPreset F(string ext) => SubtitleRules.FormatFor("a." + ext)!;
    private static SubtitleTrackChange T(int i, string l = "eng", string t = "", bool d = false, bool f = false) => new(i, l, t, d, f);
    private static ExternalSubtitle X(string codec, bool d = false, string title = "", string lang = "sin") =>
        new(Path.GetFullPath("x.srt"), 1, "00", codec, lang, title, d, false);

    private static SourceProbe Source(string codec = "subrip") => new(true, true, 3, 3, 3, "", false)
    {
        Streams = new[]
        {
            new MediaStreamInfo(0, MediaStreamType.Video, "h264") { Seconds = 3 }, new MediaStreamInfo(1, MediaStreamType.Audio, "aac") { Seconds = 3 },
            new MediaStreamInfo(2, MediaStreamType.Subtitle, codec) { Language = "eng", IsDefault = true, Dispositions = new[] { "default", "hearing_impaired" } },
            new MediaStreamInfo(3, MediaStreamType.Subtitle, codec) { Language = "tam" },
        },
    };

    private static (RemuxPlan? Plan, string? Error) Plan(string ext, SourceProbe s, SubtitleEdit e) => SubtitleRules.Plan(F(ext),
        new RemuxSettings { Streams = MetadataRules.Streams(F(ext), s).Select(RemuxStreamPick.From).ToArray(), Subtitles = e }, s);

    private static SubtitleEdit E(int[]? remove = null, SubtitleTrackChange[]? changes = null, ExternalSubtitle? add = null) =>
        new(remove ?? Array.Empty<int>(), changes ?? Array.Empty<SubtitleTrackChange>(), add);

    [Fact] public void CompatibilityMatrix()
    {
        foreach (var c in new[] { "subrip", "ass", "ssa", "webvtt" }) Assert.Null(SubtitleRules.WhyNot(F("mkv"), c));
        Assert.Null(SubtitleRules.WhyNot(F("webm"), "webvtt"));
        foreach (var (ext, c) in new[] { ("webm", "subrip"), ("mp4", "subrip"), ("m4v", "ass"), ("mov", "webvtt") })
            Assert.NotNull(SubtitleRules.WhyNot(F(ext), c));
        Assert.Null(SubtitleRules.WhyNot(F("mp4"), "mov_text"));
        Assert.Null(SubtitleRules.FormatFor("a.ts"));
        Assert.NotNull(Plan("mp4", Source("mov_text"), E(add: X("subrip"))).Error);
    }

    [Fact] public void LanguageAndTitleInputs()
    {
        foreach (var ok in new[] { "", "eng", "sin" }) Assert.Null(SubtitleRules.CheckLanguage(ok));
        foreach (var bad in new[] { "en", "ENG", "english", "e1g" }) Assert.NotNull(SubtitleRules.CheckLanguage(bad));
        Assert.Null(SubtitleRules.CheckTitle("සිංහල - full"));
        Assert.NotNull(SubtitleRules.CheckTitle("a\nb"));
        Assert.NotNull(SubtitleRules.CheckTitle(new string('a', 256)));
    }

    [Fact] public void RemoveEditAddTogether()
    {
        var (plan, error) = Plan("mkv", Source(), E(new[] { 3 }, new[] { T(2, "fre", "Full") }, X("ass", d: true)));
        Assert.Null(error);
        Assert.Equal(new[] { 0, 1, 2, -1 }, plan!.Streams.Select(s => s.Index).ToArray());
        Assert.Equal(new[] { "hearing_impaired" }, plan.Streams[2].Dispositions);      // other flags stay
        Assert.True(plan.Streams[3].IsDefault);
    }

    [Fact] public void RefusesBadPlans()
    {
        Assert.NotNull(Plan("mkv", Source(), E()).Error);                                      // nothing to do
        Assert.NotNull(Plan("mkv", Source(), E(add: X("subrip", d: true))).Error);             // two defaults
        Assert.NotNull(Plan("mkv", Source(), E(new[] { 0 })).Error);                           // not a subtitle
        Assert.NotNull(Plan("mp4", Source("mov_text"), E(changes: new[] { T(2, t: "x", d: true) })).Error);
        Assert.NotNull(Plan("mp4", Source("mov_text"), E(new[] { 2 })).Error);                 // MP4 needs a default
        Assert.NotNull(Plan("mov", Source("mov_text"), E(changes: new[] { T(3, f: true) })).Error);
        Assert.Null(Plan("mp4", Source("mov_text"), E(new[] { 2, 3 })).Error);
        var only = Source() with { Streams = Source().Streams.Skip(2).ToArray() };
        Assert.NotNull(Plan("mkv", only, E(new[] { 2 })).Error);                               // no video or audio left
    }

    [Fact] public void ExternalFileChecks()
    {
        var path = Path.Combine(_dir, "a.srt");
        Assert.NotNull(SubtitleRules.ReadFile(path).Error);
        File.WriteAllBytes(path, new byte[] { 0x31, 0xE9, 0x20 });                             // not UTF-8
        Assert.NotNull(SubtitleRules.ReadFile(path).Error);
        File.WriteAllText(path, "one");
        var chosen = new ExternalSubtitle(path, 3, SubtitleRules.Hash(File.ReadAllBytes(path)), "subrip", "", "", false, false);
        Assert.Null(SubtitleRules.Changed(chosen));
        File.WriteAllText(path, "two");
        Assert.NotNull(SubtitleRules.Changed(chosen));
        File.Delete(path);
        Assert.NotNull(SubtitleRules.Changed(chosen));
    }

    [Fact] public void VerificationRejectsWrongOutput()
    {
        var source = Source();
        var plan = Plan("mkv", source, E(new[] { 3 })).Plan!;
        var good = source with { Streams = plan.Streams };
        Assert.Null(SubtitleRules.Verify(F("mkv"), plan, source, good).Error);
        Assert.NotNull(SubtitleRules.Verify(F("mkv"), plan, source, source).Error);
        var flags = good with { Streams = plan.Streams.Select(s => s.Index == 2 ? s with { Dispositions = new[] { "default" } } : s).ToArray() };
        Assert.NotNull(SubtitleRules.Verify(F("mkv"), plan, source, flags).Error);
        Assert.NotNull(SubtitleRules.Verify(F("mkv"), plan, source, good with { Seconds = 0.5 }).Error);
    }

    [Fact] public void QueueSurvivesRestartNumbersNamesAndBlocksDuplicates()
    {
        var film = Path.Combine(_dir, "film.mkv");
        File.WriteAllText(film, "x");
        File.WriteAllText(Path.Combine(_dir, "film_subtitles.mkv"), "taken");
        var store = new ConversionQueueStore(_dir);
        var queue = new ConversionQueueService(store, () => null);
        var edit = E(new[] { 3 });
        var (job, error) = queue.AddSubtitles(film, Source(), edit, _dir);
        Assert.Null(error);
        Assert.EndsWith("film_subtitles (2).mkv", job!.Output);
        Assert.NotNull(queue.AddSubtitles(film, Source(), edit, _dir).Error);
        Assert.EndsWith("film_subtitles (3).mkv", queue.AddSubtitles(film, Source(), E(new[] { 2 }), _dir).Job!.Output);
        var again = new ConversionQueueService(store, () => null).Find(job.Id)!;
        Assert.True(SubtitleRules.Same(edit, again.Remux!.Subtitles!));
        queue.Cancel(job.Id);
        Assert.Equal(QueueStatus.Cancelled, queue.Find(job.Id)!.Status);
    }

    private static async Task Make(FfmpegEngine engine, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(engine.Location) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact] public async Task RealFfmpegAddsEditsAndRemoves()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine
        string P(string name) => Path.Combine(_dir, name);
        File.WriteAllText(P("s.srt"), "1\n00:00:00,500 --> 00:00:01,000\nආයුබෝවන්\n\n2\n00:00:01,500 --> 00:00:02,000\nb\n");
        foreach (var ext in new[] { "ass", "ssa", "vtt" }) await Make(engine, "-i", P("s.srt"), "-f", ext == "vtt" ? "webvtt" : "ass", P("s." + ext));
        File.WriteAllText(P("font.ttf"), "not a real font");
        File.WriteAllText(P("ch.txt"), ChapterEditRules.Export(new[] { new MediaChapter(0, 3_000_000_000, "Intro") }));
        await Make(engine, "-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", P("art.jpg"));
        var av = new[] { "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=3", "-f", "lavfi", "-i", "sine=d=3" };
        await Make(engine, av.Concat(new[] { "-f", "ffmetadata", "-i", P("ch.txt"), "-map_chapters", "2", "-c:v", "mpeg4", "-c:a", "aac", "-metadata", "title=Keep",
            "-attach", P("font.ttf"), "-metadata:s:2", "mimetype=application/x-truetype-font",
            "-attach", P("art.jpg"), "-metadata:s:3", "mimetype=image/jpeg", "-metadata:s:3", "filename=cover.jpg", P("v.mkv") }).ToArray());
        await Make(engine, av.Concat(new[] { "-c:v", "libvpx", "-c:a", "libopus", P("v.webm") }).ToArray());
        foreach (var ext in new[] { "mp4", "m4v", "mov" })
            await Make(engine, av.Concat(new[] { "-i", P("s.srt"), "-i", P("s.srt"), "-map", "0", "-map", "1", "-map", "2", "-map", "3",
                "-c:v", "mpeg4", "-c:a", "aac", "-c:s", "mov_text", "-metadata:s:2", "language=eng", "-metadata:s:3", "language=tam",
                "-disposition:s:0", "default", "-metadata", "title=Keep", "-f", ext == "mov" ? "mov" : "mp4", P("v." + ext) }).ToArray());

        async Task<SourceProbe> Save(string source, SubtitleEdit edit, string output)
        {
            var before = File.ReadAllBytes(P(source));
            var probe = (await engine.ProbeAsync(P(source), default))!;
            var format = SubtitleRules.FormatFor(source)!;
            var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(), Subtitles = edit };
            var result = await new ConversionService(engine).ConvertAsync(new(P(source), P(output), format) { Remux = settings }, null, default);
            Assert.True(result.State == ConversionState.Completed, source + " -> " + output + ": " + result.Message);
            Assert.Equal(before, File.ReadAllBytes(P(source)));
            return (await engine.ProbeAsync(P(output), default))!;
        }
        async Task<ExternalSubtitle> Add(string name, bool isDefault, string title)
        {
            var (file, error) = await SubtitleRules.InspectAsync(engine, P(name), default);
            Assert.True(file != null, name + ": " + error);
            return file! with { Language = "sin", Title = title, Default = isDefault, Forced = true };
        }
        static MediaStreamInfo[] Subs(SourceProbe p) => p.Streams.Where(s => s.Type == MediaStreamType.Subtitle).ToArray();

        foreach (var ext in new[] { "srt", "ass", "ssa", "vtt" })
        {
            var made = await Save("v.mkv", E(add: await Add("s." + ext, true, "සිංහල")), ext + ".mkv");
            Assert.Equal("සිංහල", Subs(made).Single().Title);
            Assert.True(Subs(made).Single().IsForced);
            Assert.Single(made.Chapters);
        }
        var two = await Save("srt.mkv", E(add: await Add("s.ass", false, "Second")), "two.mkv");
        int first = Subs(two)[0].Index, second = Subs(two)[1].Index;
        var edited = await Save("two.mkv", E(new[] { first }, new[] { T(second, "", "", d: true) }, await Add("s.vtt", false, "Third")), "mix.mkv");
        Assert.Equal(2, Subs(edited).Length);
        Assert.Null(Subs(edited)[0].Language);
        Assert.Empty(Subs(await Save("mix.mkv", E(Subs(edited).Select(s => s.Index).ToArray()), "none.mkv")));
        await Save("v.webm", E(add: await Add("s.vtt", true, "Web")), "added.webm");

        foreach (var ext in new[] { "mp4", "m4v", "mov" })
        {
            var subs = Subs((await engine.ProbeAsync(P("v." + ext), default))!);
            var made = await Save("v." + ext, E(changes: new[] { T(subs[0].Index, "eng"), T(subs[1].Index, "sin", "", d: true) }), "e." + ext);
            Assert.Equal("sin", Subs(made)[1].Language);
            await Save("e." + ext, E(new[] { Subs(made)[0].Index }), "r." + ext);
            Assert.Empty(Subs(await Save("v." + ext, E(subs.Select(s => s.Index).ToArray()), "n." + ext)));
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }
}
