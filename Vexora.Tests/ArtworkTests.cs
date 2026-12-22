using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ArtworkTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vx art % ").FullName;    // spaces and % on purpose
    public void Dispose() => Directory.Delete(_dir, true);

    private string P(string name) => Path.Combine(_dir, name);
    private static readonly MediaStreamInfo A = new(0, MediaStreamType.Audio, "aac");
    private static readonly MediaStreamInfo Art = new(1, MediaStreamType.AttachedPicture, "mjpeg");
    private static readonly SourceProbe Bare = new(false, true, null, 3, 3, "") { Streams = new[] { A } };
    private static ConversionPreset F(string name) => ArtworkRules.FormatFor(name)!;

    [Fact] public void RefusesWhatWouldFailOrLoseContent()
    {
        var withArt = Bare with { Streams = new[] { A, Art } };
        Assert.Null(ArtworkRules.FormatFor("a.mov"));
        Assert.Null(ArtworkRules.FormatFor("a.webm"));
        Assert.Null(ArtworkRules.FormatFor("a.wav"));
        Assert.Null(ArtworkRules.WhyNot(F("a.mp3"), Bare, ArtworkAction.Add, null));
        Assert.NotNull(ArtworkRules.WhyNot(F("a.mp3"), withArt, ArtworkAction.Add, null));
        Assert.NotNull(ArtworkRules.WhyNot(F("a.mp3"), withArt, ArtworkAction.Remove, 7));
        Assert.NotNull(ArtworkRules.WhyNot(F("a.ogg"), Bare, ArtworkAction.Add, null));
        Assert.Null(ArtworkRules.WhyNot(F("a.ogg"), withArt, ArtworkAction.Remove, 1));
    }

    [Fact] public void RejectsFilesThatAreNotImages()
    {
        File.WriteAllText(P("fake.png"), "this is text, not a picture at all");
        Assert.NotNull(ArtworkRules.ReadImage(P("fake.png")).Error);
        Assert.NotNull(ArtworkRules.ReadImage(P("missing.jpg")).Error);
    }

    private static async Task Ffmpeg(FfmpegEngine engine, params string[] args)
    {
        var psi = new ProcessStartInfo(engine.Location);
        foreach (var a in new[] { "-v", "error", "-y", "-nostdin" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        Assert.Equal(0, p.ExitCode);
    }

    // One packet hash per audio/video/subtitle stream: proves the content was copied, not re-encoded.
    private static async Task<string> StreamHashes(FfmpegEngine engine, string file, string output)
    {
        await Ffmpeg(engine, "-i", file, "-map", "0:V?", "-map", "0:a?", "-map", "0:s?", "-c", "copy", "-f", "streamhash", output);
        return File.ReadAllText(output);
    }

    private async Task<string> Change(FfmpegEngine engine, string source, string output, ArtworkAction action, string? image)
    {
        var probe = (await engine.ProbeAsync(source, default))!;
        var format = F(source);
        var info = image == null ? null : ArtworkRules.ReadImage(image).Image!;
        var edit = new ArtworkEdit(action, action == ArtworkAction.Add ? null : ArtworkRules.Pictures(probe)[0].Index, image, info?.Sha256, info?.Png ?? false);
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, probe).Select(RemuxStreamPick.From).ToArray(), Artwork = edit };
        var before = File.ReadAllBytes(source);
        var result = await new ConversionService(engine).ConvertAsync(new(source, output, format) { Remux = settings }, null, default);
        Assert.True(result.State == ConversionState.Completed, $"{Path.GetFileName(source)} {action}: {result.Message}");
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Equal(await StreamHashes(engine, source, P("before.hash")), await StreamHashes(engine, output, P("after.hash")));
        return output;
    }

    [Fact] public async Task RealFfmpegAddsReplacesExtractsAndRemoves()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;     // FFmpeg is optional on the build machine

        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=red:s=64x48", "-frames:v", "1", "-f", "mjpeg", P("one.jpg"));
        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=blue:s=80x80", "-frames:v", "1", "-c:v", "png", "-f", "rawvideo", P("two.png"));
        File.WriteAllText(P("meta.txt"), ";FFMETADATA1\ntitle=Keep me\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=one\n");
        foreach (var (name, codec) in new[] { ("a.mp3", "libmp3lame"), ("a.flac", "flac"), ("a.m4a", "aac"), ("a.mka", "aac") })
            await Ffmpeg(engine, "-f", "lavfi", "-i", "sine=d=2", "-i", P("meta.txt"), "-map_metadata", "1", "-map_chapters", "1", "-c:a", codec, P(name));
        foreach (var name in new[] { "v.mp4", "v.mkv" })
            await Ffmpeg(engine, "-f", "lavfi", "-i", "testsrc=s=160x120:r=10:d=2", "-f", "lavfi", "-i", "sine=d=2", "-i", P("meta.txt"),
                "-map", "0", "-map", "1", "-map_metadata", "2", "-map_chapters", "2", "-c:v", "mpeg4", "-c:a", "aac", P(name));

        foreach (var name in new[] { "a.mp3", "a.flac", "a.m4a", "a.mka", "v.mp4", "v.mkv" })
        {
            var ext = Path.GetExtension(name);
            var added = await Change(engine, P(name), P("added_" + name), ArtworkAction.Add, P("one.jpg"));
            var replaced = await Change(engine, added, P("replaced_" + name), ArtworkAction.Replace, P("two.png"));
            var probe = (await engine.ProbeAsync(replaced, default))!;
            var picture = Assert.Single(ArtworkRules.Pictures(probe));
            Assert.Equal(File.ReadAllBytes(P("two.png")), await engine.PictureAsync(replaced, picture.Index, default));
            var removed = await Change(engine, replaced, P("removed_" + name), ArtworkAction.Remove, null);
            var clean = (await engine.ProbeAsync(removed, default))!;
            Assert.Empty(ArtworkRules.Pictures(clean));
            Assert.Equal("Keep me", MetadataRules.Read(clean, ext)["title"]);
            // A metadata edit (Phase 6A) still keeps artwork added here.
            var q = new ConversionQueueService(new ConversionQueueStore(Directory.CreateDirectory(P("q" + name)).FullName), () => engine);
            var job = q.AddMetadata(added, (await engine.ProbeAsync(added, default))!, new Dictionary<string, string> { ["title"] = "Z" }, _dir).Job!;
            q.RunJob(job.Id);
            await q.Idle;
            Assert.True(q.Find(job.Id)!.Status == QueueStatus.Completed, q.Find(job.Id)!.Message);
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }

    [Fact] public async Task RealFfmpegRemovesFromOggAndKeepsOtherPictures()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=red:s=64x48", "-frames:v", "1", "-f", "mjpeg", P("one.jpg"));
        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=blue:s=80x80", "-frames:v", "1", "-c:v", "png", "-f", "rawvideo", P("two.png"));

        // Ogg stores a picture as a base64 tag (the FLAC picture block).
        var data = File.ReadAllBytes(P("one.jpg"));
        var block = new MemoryStream();
        void Int(int v) { var b = BitConverter.GetBytes(v); Array.Reverse(b); block.Write(b); }
        Int(3); Int(10); block.Write("image/jpeg"u8); Int(0); Int(64); Int(48); Int(24); Int(0); Int(data.Length); block.Write(data);
        File.WriteAllText(P("pic.txt"), ";FFMETADATA1\ntitle=Keep me\nMETADATA_BLOCK_PICTURE=" + Convert.ToBase64String(block.ToArray()).Replace("=", "\\=") + "\n");
        foreach (var (name, codec) in new[] { ("a.ogg", "libvorbis"), ("a.opus", "libopus") })
        {
            await Ffmpeg(engine, "-f", "lavfi", "-i", "sine=d=2", "-i", P("pic.txt"), "-map_metadata:s:0", "1", "-c:a", codec, P(name));
            Assert.Single(ArtworkRules.Pictures((await engine.ProbeAsync(P(name), default))!));
            var clean = await Change(engine, P(name), P("removed_" + name), ArtworkAction.Remove, null);
            var probe = (await engine.ProbeAsync(clean, default))!;
            Assert.Empty(ArtworkRules.Pictures(probe));
            Assert.Equal("Keep me", MetadataRules.Read(probe, Path.GetExtension(name))["title"]);
        }

        // Two pictures: replacing the first leaves the second byte for byte.
        foreach (var name in new[] { "two.mp3", "two.mkv" })
        {
            var pictures = name.EndsWith("mkv")
                ? new[] { "-f", "lavfi", "-i", "sine=d=2", "-c:a", "aac", "-attach", P("one.jpg"), "-metadata:s:1", "mimetype=image/jpeg", "-metadata:s:1", "filename=cover.jpg",
                    "-attach", P("two.png"), "-metadata:s:2", "mimetype=image/png", "-metadata:s:2", "filename=back.png" }
                : new[] { "-f", "lavfi", "-i", "sine=d=2", "-f", "jpeg_pipe", "-i", P("one.jpg"), "-f", "png_pipe", "-i", P("two.png"), "-map", "0", "-map", "1", "-map", "2",
                    "-c:a", "libmp3lame", "-c:v", "copy", "-disposition:v", "attached_pic" };
            await Ffmpeg(engine, pictures.Append(P(name)).ToArray());
            var output = await Change(engine, P(name), P("new_" + name), ArtworkAction.Replace, P("two.png"));
            Assert.Equal(2, ArtworkRules.Pictures((await engine.ProbeAsync(output, default))!).Count);
        }
    }

    private sealed class Fake(Action? during) : IConversionEngine
    {
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(new HashSet<string>(), new HashSet<string>()));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) =>
            Task.FromResult<SourceProbe?>(path.EndsWith(".vxpart") ? Bare : Bare with { Streams = new[] { A, Art } });
        public Task<EngineResult> RunAsync(string s, string temp, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        {
            File.WriteAllText(temp, "x");
            during?.Invoke();
            return Task.FromResult(new EngineResult(during != null, "boom"));
        }
    }

    [Fact] public async Task FailureOrCancellationDuringTheRunRemovesTheTemporaryFile()
    {
        File.WriteAllText(P("a.mp3"), "s");
        var settings = new RemuxSettings { Streams = new[] { RemuxStreamPick.From(A), RemuxStreamPick.From(Art) }, Artwork = new(ArtworkAction.Remove, 1) };
        using var stop = new CancellationTokenSource();
        foreach (var (engine, expected) in new[] { (new Fake(null), ConversionState.Failed), (new Fake(stop.Cancel), ConversionState.Cancelled) })
        {
            var result = await new ConversionService(engine, _ => long.MaxValue)
                .ConvertAsync(new(P("a.mp3"), P("out.mp3"), F("a.mp3")) { Remux = settings }, null, stop.Token);
            Assert.Equal(expected, result.State);
            Assert.False(File.Exists(P("out.mp3")));
            Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
        }
    }

    [Fact] public async Task DamagedImageAndCancellationLeaveNothingBehind()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        await Ffmpeg(engine, "-f", "lavfi", "-i", "sine=d=2", "-c:a", "libmp3lame", P("a.mp3"));
        await Ffmpeg(engine, "-f", "lavfi", "-i", "color=c=red:s=64x48", "-frames:v", "1", "-f", "mjpeg", P("one.jpg"));
        File.WriteAllBytes(P("cut.jpg"), File.ReadAllBytes(P("one.jpg"))[..200]);
        var probe = (await engine.ProbeAsync(P("a.mp3"), default))!;

        async Task<ConversionResult> Run(string image, CancellationToken ct)
        {
            var info = ArtworkRules.Inspect(File.ReadAllBytes(image))!;
            var settings = new RemuxSettings { Streams = probe.Streams.Select(RemuxStreamPick.From).ToArray(),
                Artwork = new(ArtworkAction.Add, null, image, info.Sha256, info.Png) };
            return await new ConversionService(engine).ConvertAsync(new(P("a.mp3"), P("out.mp3"), F("a.mp3")) { Remux = settings }, null, ct);
        }

        Assert.Equal(ConversionState.Failed, (await Run(P("cut.jpg"), default)).State);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Equal(ConversionState.Cancelled, (await Run(P("one.jpg"), stop.Token)).State);
        Assert.False(File.Exists(P("out.mp3")));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart*"));
    }

    [Fact] public void QueuedChangeSurvivesRestart()
    {
        File.WriteAllText(P("a.mp3"), "s");
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => null);
        var (job, error) = Q().AddArtwork(P("a.mp3"), Bare with { Streams = new[] { A, Art } }, new(ArtworkAction.Remove, 1), _dir);
        Assert.Null(error);
        Assert.Equal("a_cover.mp3", Path.GetFileName(job!.Output));
        Assert.Equal(new ArtworkEdit(ArtworkAction.Remove, 1), Q().Jobs.Single().Remux!.Artwork);
    }
}
