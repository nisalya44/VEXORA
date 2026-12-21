using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class EncodingProfileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxenc").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static ConversionPreset P(string id) => ConversionPresets.All.First(p => p.Id == id);
    private static EngineCapabilities Caps(params string[] hardware) => new(
        new HashSet<string> { "libx264", "libx265", "libsvtav1", "aac", "libmp3lame", "h264_nvenc", "h264_qsv" },
        new HashSet<string> { "mp4", "matroska", "mp3", "ipod" }) { Hardware = hardware.ToHashSet() };
    private EncodingProfileService Service() => new(new EncodingProfileStore(_dir));
    private static string Args(EncodingSettings s, string encoder, string preset = "mp4") =>
        string.Join(' ', EncodingArguments.Apply(P(preset), s, encoder).Args);
    private string Source() { var p = Path.Combine(_dir, "in.mkv"); File.WriteAllText(p, "s"); return p; }
    private static EncodingSelection Sel(EncodingSettings s) => new("x", "X", s);

    private sealed class Fake(EngineCapabilities caps, params string[] failing) : IConversionEngine
    {
        public List<ConversionPreset> Runs = new();
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(caps);
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(new(true, true, 10, 10, 10, ""));
        public Task<EngineResult> RunAsync(string s, string temp, ConversionPreset p, Action<double, double?> progress, CancellationToken ct)
        {
            Runs.Add(p);
            File.WriteAllText(temp, "x");
            return Task.FromResult(new EngineResult(!failing.Any(p.Args.Contains), "init failed"));
        }
    }

    [Fact] public void ProfilesCreateUpdateDuplicateDeleteAndPersist()
    {
        var s = Service();
        var made = s.Create("Mine", new() { Quality = 25 }).Profile!;
        Assert.Null(s.Create("mine", new()).Profile);
        Assert.Equal("Renamed", s.Update(made.Id, "Renamed", new() { Quality = 30 }).Profile!.Name);
        Assert.NotEqual(made.Id, s.Duplicate(made.Id).Profile!.Id);
        var again = Service();
        Assert.Equal(30, again.All.First(p => p.Id == made.Id).Settings.Quality);
        Assert.Null(again.Delete(made.Id));
        Assert.DoesNotContain(Service().All, p => p.Id == made.Id);
    }

    [Fact] public void BuiltInsAreProtected()
    {
        var s = Service();
        Assert.NotNull(s.Delete("builtin-best"));
        Assert.Null(s.Update("builtin-best", "x", new()).Profile);
        Assert.Null(s.Create("Best Quality", new()).Profile);
    }

    [Fact] public void DamagedFileFallsBackToBackupAndBadEntriesAreIgnored()
    {
        var s = Service();
        s.Create("One", new()); s.Create("Two", new());
        var file = Path.Combine(_dir, "conversion-profiles.json");
        File.WriteAllText(file, "{broken");
        Assert.Contains(Service().All, p => p.Name == "One");
        File.WriteAllText(file, "[{\"Id\":\"builtin-best\",\"Name\":\"Evil\",\"Settings\":{}},{\"Id\":\"c\",\"Name\":\"Bad\",\"Settings\":{\"Quality\":999}},5]");
        Assert.Equal(EncodingProfileService.BuiltIns.Count, Service().All.Count);
    }

    [Fact] public void InvalidValuesAreRefused()
    {
        foreach (var bad in new EncodingSettings[]
        {
            new() { Quality = 52 }, new() { Codec = (VideoCodec)9 }, new() { Fps = 23 }, new() { AudioKbps = 1 },
            new() { Rate = RateControl.Bitrate, VideoMbps = double.NaN }, new() { Resolution = VideoResolution.Custom, Width = 101 },
        }) Assert.NotNull(EncodingRules.Validate(bad));
        Assert.Null(EncodingRules.Validate(new() { Codec = VideoCodec.Av1, Quality = 60 }));
    }

    [Fact] public void VideoSettingsOnlyApplyToRealVideoFormats()
    {
        Assert.True(EncodingRules.VideoApplies(P("mp4")) && EncodingRules.VideoApplies(P("mkv")));
        Assert.False(EncodingRules.Applies(P("mkv-copy")) || EncodingRules.Applies(P("flac")));
        Assert.False(EncodingRules.VideoApplies(P("audio-mp4")));
        var a = EncodingArguments.Apply(P("audio-mp4"), new() { AudioKbps = 320, Codec = VideoCodec.Av1 }, null).Args;
        Assert.Contains("320k", a); Assert.Contains("stillimage", a);
    }

    [Fact] public void ArgumentsSuitEachEncoder()
    {
        Assert.Contains("-preset slow -crf 18", Args(new() { Quality = 18, Speed = EncodeSpeed.Slow }, "libx264"));
        Assert.Contains("-tag:v hvc1", Args(new() { Codec = VideoCodec.H265 }, "libx265"));
        Assert.DoesNotContain("hvc1", Args(new() { Codec = VideoCodec.H265 }, "libx265", "mkv"));
        Assert.Contains("-preset 8 -crf 35", Args(new() { Codec = VideoCodec.Av1, Quality = 35 }, "libsvtav1"));
        var nv = Args(new(), "h264_nvenc");
        Assert.Contains("-preset p4 -rc vbr -cq 21", nv); Assert.DoesNotContain("-crf", nv);
        Assert.Contains("-global_quality 21", Args(new(), "h264_qsv"));
        Assert.Contains("-qp_i 21", Args(new(), "h264_amf"));
        Assert.Contains("-b:v 4500k -maxrate 6750k -bufsize 9000k", Args(new() { Rate = RateControl.Bitrate, VideoMbps = 4.5 }, "libx264"));
        var f = Args(new() { Resolution = VideoResolution.P720, Fps = 25, AudioKbps = 128 }, "libx264");
        Assert.Contains("scale=-2:720", f);
        Assert.Contains("min(720,ih)", Args(new() { Resolution = VideoResolution.P720, AllowUpscale = false }, "libx264")); Assert.Contains(",fps=25", f); Assert.Contains("-b:a 128k", f);
    }

    [Fact] public void HardwareFollowsThePolicy()
    {
        var c = Caps("h264_nvenc");
        Assert.Equal(new[] { "libx264" }, Encoders.Candidates(new(), c));
        Assert.Equal(new[] { "h264_nvenc", "libx264" }, Encoders.Candidates(new() { Hardware = HardwarePolicy.PreferHardware }, c));
        Assert.Empty(Encoders.Candidates(new() { Hardware = HardwarePolicy.RequireHardware }, Caps()));
        Assert.DoesNotContain(Service().Available(P("mp4"), Caps()), p => p.Id == "builtin-hw");
    }

    [Theory]
    [InlineData(HardwarePolicy.PreferHardware, ConversionState.Completed, 2)]
    [InlineData(HardwarePolicy.RequireHardware, ConversionState.Failed, 1)]
    public async Task FallbackOnlyWhenAllowed(HardwarePolicy policy, ConversionState expected, int runs)
    {
        var e = new Fake(Caps("h264_nvenc"), "h264_nvenc");
        var r = await new ConversionService(e, _ => long.MaxValue).ConvertAsync(
            new(Source(), Path.Combine(_dir, "o.mp4"), P("mp4")) { Encoding = Sel(new() { Hardware = policy }) }, null, default);
        Assert.Equal(expected, r.State);
        Assert.Equal(runs, e.Runs.Count);
    }

    [Fact] public async Task QueuedJobKeepsItsSnapshot()
    {
        var profiles = Service();
        var made = profiles.Create("Mine", new() { Quality = 33 }).Profile!;
        var e = new Fake(Caps());
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => e, _ => long.MaxValue);
        q.AddBatch(new (string, SourceProbe?)[] { (Source(), new(true, true, 10, 10, 10, "")) }, P("mp4"), _dir, new(made.Id, made.Name, made.Settings));
        profiles.Update(made.Id, "Mine", new() { Quality = 10 });
        profiles.Delete(made.Id);
        var restored = new ConversionQueueService(new ConversionQueueStore(_dir), () => e, _ => long.MaxValue);
        Assert.Equal(33, restored.Jobs[0].Encoding!.Settings.Quality);
        restored.Start();
        await restored.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(QueueStatus.Completed, restored.Jobs[0].Status);
        Assert.Contains("33", e.Runs[0].Args);
    }

    [Fact] public async Task OldQueueFilesStillRunWithTheOriginalArguments()
    {
        var src = Source();
        File.WriteAllText(Path.Combine(_dir, "conversion-queue.json"), System.Text.Json.JsonSerializer.Serialize(new[]
            { new { Id = "old", Source = src, Output = Path.Combine(_dir, "old.mp4"), PresetId = "mp4", Status = "Queued" } }));
        var e = new Fake(Caps());
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => e, _ => long.MaxValue);
        Assert.Null(q.Jobs[0].Encoding);
        q.Start();
        await q.Idle.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(P("mp4").Args, e.Runs[0].Args);
    }

    [Theory]
    [InlineData(true, 1920, 1080)]
    [InlineData(false, 640, 360)]
    public async Task RealFfmpegUpscalesOnlyWhenAllowed(bool upscale, int width, int height)
    {
        var engine = FfmpegEngine.Find(Array.Empty<string?>());
        if (engine == null) return;
        var src = Path.Combine(_dir, "small.mkv");
        using (var make = System.Diagnostics.Process.Start(OperatingSystem.IsWindows() ? engine.Location : "ffmpeg", new[]
            { "-v", "error", "-f", "lavfi", "-i", "testsrc=s=640x360:d=1:r=30", "-c:v", "mpeg4", src }))
            make.WaitForExit();
        var output = Path.Combine(_dir, "big.mp4");
        var settings = new EncodingSettings { Resolution = VideoResolution.P1080, AllowUpscale = upscale, Speed = EncodeSpeed.Fastest };
        var r = await new ConversionService(engine).ConvertAsync(new(src, output, P("mp4")) { Encoding = Sel(settings) }, null, default);
        Assert.True(r.State == ConversionState.Completed, r.Message);
        Assert.Contains($"{width}x{height}", (await engine.ProbeAsync(output, default))!.Summary);
    }

    [Theory]
    [InlineData(VideoCodec.H264, "mp4")]
    [InlineData(VideoCodec.H265, "mp4")]
    [InlineData(VideoCodec.Av1, "mkv")]
    public async Task RealFfmpegEncodesEachCodecWhenPresent(VideoCodec codec, string format)
    {
        var engine = FfmpegEngine.Find(Array.Empty<string?>());
        if (engine == null) return;
        var settings = new EncodingSettings { Codec = codec, Quality = 30, Speed = EncodeSpeed.Fastest, Resolution = VideoResolution.P480, Fps = 24 };
        var caps = await engine.GetCapabilitiesAsync(default);
        if (Encoders.WhyUnavailable(P(format), settings, caps) != null) return;
        var src = Path.Combine(_dir, "real.mkv");
        using (var make = System.Diagnostics.Process.Start(OperatingSystem.IsWindows() ? engine.Location : "ffmpeg", new[]
            { "-v", "error", "-f", "lavfi", "-i", "testsrc=s=641x361:d=1:r=30", "-f", "lavfi", "-i", "sine=d=1", "-c:v", "mpeg4", "-vf", "scale=640:360", "-c:a", "aac", "-shortest", src }))
            make.WaitForExit();
        var r = await new ConversionService(engine).ConvertAsync(new(src, Path.Combine(_dir, "out." + format), P(format)) { Encoding = Sel(settings) }, null, default);
        Assert.True(r.State == ConversionState.Completed, r.Message);
    }
}
