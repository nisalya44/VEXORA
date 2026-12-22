using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class MetadataTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxtags").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset F(string name) => MetadataRules.FormatFor(name)!;
    private static readonly MediaStreamInfo V = new(0, MediaStreamType.Video, "h264");
    private static readonly MediaStreamInfo A = new(1, MediaStreamType.Audio, "aac");
    private static readonly SourceProbe Film = new(true, true, 10, 10, 10, "") { Streams = new[] { V, A },
        Tags = new Dictionary<string, string> { ["TITLE"] = "Old", ["DATE_RELEASED"] = "2001" } };
    private static Dictionary<string, string> Edit(string key, string value) => new() { [key] = value };
    private string File_(string name) { var p = Path.Combine(_dir, name); File.WriteAllText(p, "s"); return p; }

    [Fact] public void ReadsAliasesAndReportsOnlyChanges()
    {
        var current = MetadataRules.Read(Film, ".mkv");
        Assert.Equal("Old", current["title"]);
        Assert.Equal("2001", current["date"]);
        var changes = MetadataRules.Changes(current, new Dictionary<string, string> { ["title"] = "Old", ["artist"] = "Me" });
        Assert.Equal(new[] { "artist" }, changes.Keys.ToArray());
    }

    [Fact] public void ValidatesValuesAndFormatLimits()
    {
        Assert.Null(MetadataRules.Validate(Edit("track", "3/12"), F("a.mp4")));
        Assert.Null(MetadataRules.Validate(Edit("title", ""), F("a.mp4")));
        Assert.NotNull(MetadataRules.Validate(Edit("track", "three"), F("a.mp4")));
        Assert.NotNull(MetadataRules.Validate(Edit("date", "2024-13"), F("a.mp4")));
        Assert.NotNull(MetadataRules.Validate(Edit("track", "1"), F("a.mov")));
        Assert.NotNull(MetadataRules.Validate(Edit("title", "a\0b"), F("a.mp4")));
        Assert.Null(MetadataRules.FormatFor("a.avi"));
    }

    [Fact] public void RefusesFilesThatWouldLoseContent()
    {
        var data = Film with { Streams = new[] { V, new MediaStreamInfo(2, MediaStreamType.Data, "unknown") } };
        Assert.NotNull(MetadataRules.WhyNot(F("a.mov"), data));
        var art = Film with { Streams = new[] { A, new MediaStreamInfo(2, MediaStreamType.AttachedPicture, "mjpeg") } };
        Assert.NotNull(MetadataRules.WhyNot(F("a.ogg"), art));
        Assert.Null(MetadataRules.WhyNot(F("a.mp3"), art));
    }

    [Fact] public void ArgumentsCopyEverythingAndPassValuesAsSingleArguments()
    {
        var plan = new RemuxPlan(new[] { V, A }, true, true) { Edit = new(".mp4", Edit("title", "a \"b\" & c=d")) };
        var args = FfmpegEngine.Arguments("in.mp4", "out", F("a.mp4") with { Remux = plan }).ToList();
        Assert.Contains("title=a \"b\" & c=d", args);
        Assert.Equal("copy", args[args.IndexOf("-c") + 1]);
    }

    [Fact] public void QueuedEditSurvivesRestartAndUsesANewName()
    {
        var src = File_("film.mkv");
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => null);
        var (job, error) = Q().AddMetadata(src, Film, Edit("title", "New"), _dir);
        Assert.Null(error);
        Assert.Equal("film_tagged.mkv", Path.GetFileName(job!.Output));
        Assert.Equal("New", Q().Jobs.Single().Remux!.TagEdits!["title"]);
        Assert.NotNull(Q().AddMetadata(src, Film, Edit("title", "New"), _dir).Error);
    }

    [Fact] public async Task RealFfmpegKeepsStreamsChaptersAttachmentsAndCoverArt()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine

        async Task Make(params string[] args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(engine.Location);
            foreach (var a in new[] { "-v", "error", "-y", "-nostdin" }.Concat(args)) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            await p.WaitForExitAsync();
            Assert.Equal(0, p.ExitCode);
        }
        string P(string name) => Path.Combine(_dir, name);
        await Make("-f", "lavfi", "-i", "color=c=red:s=64x64", "-frames:v", "1", P("art.jpg"));
        File.WriteAllText(P("chapters.txt"), ";FFMETADATA1\ntitle=Old\nartist=Someone\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1500\ntitle=one\n");
        File.WriteAllText(P("font.ttf"), "not a real font");
        var av = new[] { "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=3", "-f", "lavfi", "-i", "sine=d=3" };
        var tags = new[] { "-f", "ffmetadata", "-i", P("chapters.txt") };
        await Make(av.Concat(tags).Concat(new[] { "-map", "0", "-map", "1", "-map_metadata", "2", "-map_chapters", "2", "-c:v", "mpeg4", "-c:a", "aac",
            "-attach", P("font.ttf"), "-metadata:s:2", "mimetype=application/x-truetype-font",
            "-attach", P("art.jpg"), "-metadata:s:3", "mimetype=image/jpeg", "-metadata:s:3", "filename=cover.jpg", P("a.mkv") }).ToArray());
        await Make(av.Concat(new[] { "-i", P("art.jpg") }).Concat(tags).Concat(new[] { "-map", "0", "-map", "1", "-map", "2", "-map_metadata", "3", "-map_chapters", "3",
            "-c:v", "mpeg4", "-c:a", "aac", "-c:v:1", "copy", "-disposition:v:1", "attached_pic", P("a.mp4") }).ToArray());
        foreach (var (name, codec) in new[] { ("a.mp3", "libmp3lame"), ("a.flac", "flac"), ("a.m4a", "aac") })
            await Make("-f", "lavfi", "-i", "sine=d=3", "-i", P("art.jpg"), "-map", "0", "-map", "1", "-c:a", codec, "-c:v", "copy",
                "-disposition:v", "attached_pic", "-metadata", "title=Old", "-metadata", "artist=Someone", P(name));
        foreach (var (name, codec) in new[] { ("a.ogg", "libvorbis"), ("a.opus", "libopus"), ("a.wav", "pcm_s16le") })
            await Make("-f", "lavfi", "-i", "sine=d=3", "-c:a", codec, "-metadata", "title=Old", "-metadata", "artist=Someone", P(name));

        foreach (var name in new[] { "a.mkv", "a.mp4", "a.mp3", "a.flac", "a.m4a", "a.ogg", "a.opus", "a.wav" })
        {
            var source = P(name);
            var before = File.ReadAllBytes(source);
            var probe = (await engine.ProbeAsync(source, default))!;
            var format = F(source);
            var edits = new Dictionary<string, string> { ["title"] = "New \"title\" & more", ["artist"] = "", ["track"] = "3", ["date"] = "2024" };
            var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(), TagEdits = edits };
            var output = P("out_" + name);
            var result = await new ConversionService(engine).ConvertAsync(new(source, output, format) { Remux = settings }, null, default);
            Assert.True(result.State == ConversionState.Completed, name + ": " + result.Message);
            var made = (await engine.ProbeAsync(output, default))!;
            Assert.Equal("New \"title\" & more", MetadataRules.Read(made, format.Extension)["title"]);
            Assert.Equal("", MetadataRules.Read(made, format.Extension)["artist"]);
            Assert.Equal(before, File.ReadAllBytes(source));
            Assert.Equal(probe.Streams.Count(s => s.IsAttachedPicture), made.Streams.Count(s => s.IsAttachedPicture));
            Assert.Equal(probe.Streams.Count(s => s.Type == MediaStreamType.Attachment), made.Streams.Count(s => s.Type == MediaStreamType.Attachment));
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }
}
