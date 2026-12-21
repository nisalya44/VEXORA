using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ConversionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxconv").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset P(string id) => ConversionPresets.All.First(p => p.Id == id);
    private string In(string name) => Path.Combine(_dir, name);
    private string Source(string name = "in.mp4") { var p = In(name); File.WriteAllText(p, "original"); return p; }
    private int Parts() => Directory.GetFiles(_dir, "*.vxpart").Length;

    private sealed class FakeEngine : IConversionEngine
    {
        public bool Succeed = true, Write = true;
        public double OutputSeconds = 10;
        public CancellationTokenSource? CancelDuringRun;
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct)
        {
            double s = path.EndsWith(".vxpart") ? OutputSeconds : 10;
            return Task.FromResult<SourceProbe?>(new SourceProbe(true, true, s, s, s, ""));
        }
        public Task<EngineResult> RunAsync(string source, string temp, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
        {
            if (Write) File.WriteAllText(temp, "converted");
            CancelDuringRun?.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new EngineResult(Succeed, "boom"));
        }
    }

    private Task<ConversionResult> Run(FakeEngine e, ConversionRequest r, CancellationToken ct = default, long free = long.MaxValue) =>
        new ConversionService(e, _ => free).ConvertAsync(r, null, ct);

    [Fact] public void OnlyEncodersThatExistAreOffered()
    {
        var caps = new EngineCapabilities(new HashSet<string> { "aac", "pcm_s16le" }, new HashSet<string> { "mp4", "wav", "ipod" });
        Assert.Equal("m4a,wav", string.Join(",", ConversionPresets.Available(caps).Select(p => p.Id)));
    }

    [Fact] public void SourceAsOutputIsRefusedEvenWithOverwrite()
    {
        var src = Source();
        Assert.NotNull(ConversionRules.Validate(new(src, In("IN.mp4"), P("mp4"), true)));
    }

    [Fact] public void BadOutputPathsAreRefused()
    {
        var src = Source();
        Assert.NotNull(ConversionRules.Validate(new(src, Path.Combine(_dir, "missing", "a.mp4"), P("mp4"))));
        Assert.NotNull(ConversionRules.Validate(new(src, In("a.avi"), P("mp4"))));
        Assert.NotNull(ConversionRules.Validate(new(src, "a.mp4", P("mp4"))));
        Assert.Null(ConversionRules.Validate(new(src, In("a.mp4"), P("mp4"))));
    }

    [Fact] public void StatesOnlyMoveForward()
    {
        Assert.True(ConversionStates.CanMove(ConversionState.Validating, ConversionState.Completed));
        Assert.False(ConversionStates.CanMove(ConversionState.Converting, ConversionState.Completed));
        Assert.False(ConversionStates.CanMove(ConversionState.Failed, ConversionState.Completed));
    }

    [Fact] public void ProgressIsNeverInvented()
    {
        Assert.Null(ConversionRules.Progress(5, 2, null).Percent);
        Assert.Null(ConversionRules.Progress(5, null, 10).Eta);
        Assert.Equal(99, ConversionRules.Progress(20, 1, 10).Percent);
    }

    [Fact] public async Task SuccessPublishesTheFileAndKeepsTheSource()
    {
        var src = Source();
        var r = await Run(new FakeEngine(), new(src, In("out.mp4"), P("mp4")));
        Assert.Equal(ConversionState.Completed, r.State);
        Assert.Equal("converted", File.ReadAllText(In("out.mp4")));
        Assert.Equal("original", File.ReadAllText(src));
        Assert.Equal(0, Parts());
    }

    [Fact] public async Task ExistingOutputNeedsPermissionAndSurvivesFailure()
    {
        var src = Source(); File.WriteAllText(In("out.mp4"), "old");
        Assert.Equal(ConversionState.Failed, (await Run(new FakeEngine(), new(src, In("out.mp4"), P("mp4")))).State);
        Assert.Equal(ConversionState.Failed, (await Run(new FakeEngine { Succeed = false }, new(src, In("out.mp4"), P("mp4"), true))).State);
        Assert.Equal("old", File.ReadAllText(In("out.mp4")));
        Assert.Equal(ConversionState.Completed, (await Run(new FakeEngine(), new(src, In("out.mp4"), P("mp4"), true))).State);
        Assert.Equal("converted", File.ReadAllText(In("out.mp4")));
    }

    [Fact] public async Task FailedEmptyOrShortOutputIsNotSuccess()
    {
        var src = Source();
        foreach (var e in new[] { new FakeEngine { Succeed = false }, new FakeEngine { Write = false }, new FakeEngine { OutputSeconds = 3 } })
        {
            Assert.Equal(ConversionState.Failed, (await Run(e, new(src, In("out.mp4"), P("mp4")))).State);
            Assert.False(File.Exists(In("out.mp4")));
            Assert.Equal(0, Parts());
        }
    }

    [Fact] public async Task CancellationCleansUp()
    {
        using var cts = new CancellationTokenSource();
        var r = await Run(new FakeEngine { CancelDuringRun = cts }, new(Source(), In("out.mp4"), P("mp4")), cts.Token);
        Assert.Equal(ConversionState.Cancelled, r.State);
        Assert.False(File.Exists(In("out.mp4")));
        Assert.Equal(0, Parts());
    }

    [Fact] public async Task LowDiskSpaceStopsBeforeEncoding() =>
        Assert.Equal(ConversionState.Failed, (await Run(new FakeEngine(), new(Source(), In("out.mp4"), P("mp4")), free: 1)).State);

    // Real encoder test. It does nothing when FFmpeg is not on PATH.
    [Fact] public async Task RealFfmpegConvertsVideoAndAudio()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        var src = In("real source ünï.mp4");
        var psi = new System.Diagnostics.ProcessStartInfo(engine.Location) { UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc=size=321x241:rate=25:duration=3", "-f", "lavfi", "-i", "sine=duration=3", "-c:v", "mpeg4", "-c:a", "aac", src })
            psi.ArgumentList.Add(a);
        using (var p = System.Diagnostics.Process.Start(psi)!) await p.WaitForExitAsync();
        var presets = ConversionPresets.Available(await engine.GetCapabilitiesAsync(default));
        Assert.Equal(ConversionPresets.All.Count, presets.Count);
        foreach (var preset in presets.Where(p => !p.FromAudio))     // audio-to-MP4 refuses a source that already has video
        {
            var r = await new ConversionService(engine).ConvertAsync(new(src, In(preset.Id + "-out" + preset.Extension), preset), null, default);
            Assert.Equal("Conversion completed.", r.Message);
        }
        var refused = await new ConversionService(engine).ConvertAsync(new(src, In("v.mp4"), P("audio-mp4")), null, default);
        Assert.Equal(ConversionState.Failed, refused.State);
        var fromAudio = await new ConversionService(engine).ConvertAsync(new(In("mp3-out.mp3"), In("from-audio.mp4"), P("audio-mp4")), null, default);
        Assert.Equal("Conversion completed.", fromAudio.Message);
        var bad = await new ConversionService(engine).ConvertAsync(new(Source("junk.mp4"), In("junk.mp3"), P("mp3")), null, default);
        Assert.Equal(ConversionState.Failed, bad.State);
        using var cts = new CancellationTokenSource(1);
        var cancelled = await new ConversionService(engine).ConvertAsync(new(src, In("c.mkv"), P("mkv")), null, cts.Token);
        Assert.Equal(ConversionState.Cancelled, cancelled.State);
        Assert.Equal(0, Parts());
    }

    [Fact] public void AudioToMp4OnlyFitsAudioOnlySources()
    {
        var p = P("audio-mp4");
        Assert.True(ConversionPresets.Fits(p, new SourceProbe(false, true, null, 5, 5, "")));
        Assert.True(ConversionPresets.Fits(p, new SourceProbe(false, true, null, 5, 5, "", true)));
        Assert.False(ConversionPresets.Fits(p, new SourceProbe(true, true, 5, 5, 5, "")));
        Assert.False(ConversionPresets.Fits(P("mp4"), new SourceProbe(false, true, null, 5, 5, "")));
        Assert.Equal(5, new SourceProbe(false, true, null, 5, 5, "").Expected(p));
    }

    [Fact] public void AudioToMp4UsesCoverArtOrABlackScreen()
    {
        var cover = FfmpegEngine.Arguments("a.mp3", "o.vxpart", P("audio-mp4"), hasCover: true);
        var black = FfmpegEngine.Arguments("a.mp3", "o.vxpart", P("audio-mp4"), hasCover: false);
        Assert.Contains("-filter_complex", cover);
        Assert.DoesNotContain("lavfi", cover);
        Assert.Contains("lavfi", black);
        Assert.DoesNotContain("-filter_complex", black);
        Assert.Contains("-shortest", black);
    }
}
