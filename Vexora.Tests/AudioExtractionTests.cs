using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class AudioExtractionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxaudio").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly AudioTrackInfo English = new(1, 1, "aac") { Language = "eng", Channels = 6, SampleRate = 48000, Seconds = 10, IsDefault = false };
    private static readonly AudioTrackInfo Sinhala = new(3, 2, "ac3") { Language = "sin", Channels = 2, SampleRate = 48000, Seconds = 10, IsDefault = true };
    private static readonly SourceProbe Film = new(true, true, 10, 10, 10, "") { AudioTracks = new[] { English, Sinhala } };
    private static ConversionPreset Preset(string id) => ConversionPresets.All.First(p => p.Id == id);
    private static AudioExportSettings Options(AudioTrackInfo t) => new() { Track = AudioTrackPick.From(t) };

    private sealed class FakeEngine : IConversionEngine
    {
        public List<ConversionPreset> Runs = new();
        public SourceProbe Source = Film;
        public bool Fail;
        public Task<EngineCapabilities> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new EngineCapabilities(
            new HashSet<string> { "libmp3lame", "aac", "flac", "libopus", "libvorbis", "pcm_s16le" },
            new HashSet<string> { "mp3", "ipod", "flac", "opus", "ogg", "wav", "adts" }));
        public Task<SourceProbe?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult<SourceProbe?>(
            path.EndsWith(".vxpart") ? new SourceProbe(false, true, null, 10, 10, "") : Source);
        public Task<EngineResult> RunAsync(string source, string temp, ConversionPreset preset, Action<double, double?> progress, CancellationToken ct)
        {
            Runs.Add(preset);
            File.WriteAllText(temp, "x");
            return Task.FromResult(new EngineResult(!Fail, "boom"));
        }
    }

    private readonly FakeEngine _engine = new();
    private string Source(string name = "film") { var p = Path.Combine(_dir, name + ".mkv"); File.WriteAllText(p, "s"); return p; }
    private ConversionQueueService Queue() => new(new ConversionQueueStore(_dir), () => _engine, _ => long.MaxValue);
    private static Task Done(ConversionQueueService q) => q.Idle.WaitAsync(TimeSpan.FromSeconds(30));

    [Fact] public void ExtractingAllTracksMakesOneUniqueJobPerTrackAndRefusesDuplicates()
    {
        var q = Queue(); var src = Source();
        File.WriteAllText(Path.Combine(_dir, "film_track1_eng.mp3"), "keep");
        var all = new[] { (src, English), (src, Sinhala) };
        Assert.Equal(2, q.AddExtraction(all, Preset("mp3"), _dir, new()).Added);
        Assert.Equal(new[] { "film_track1_eng (2).mp3", "film_track2_sin.mp3" }, q.Jobs.Select(j => Path.GetFileName(j.Output)).ToArray());
        Assert.Equal(new[] { 1, 3 }, q.Jobs.Select(j => j.Audio!.Track!.Index).ToArray());
        Assert.Equal(2, q.AddExtraction(all, Preset("mp3"), _dir, new()).Rejected.Count);
    }

    [Fact] public async Task JobKeepsItsTrackAndSettingsAfterRestartAndRunsInOrder()
    {
        var src = Source();
        var encoding = new EncodingSelection("audio-export", "128 kbps", new() { AudioKbps = 128 });
        Queue().AddExtraction(new[] { (src, English), (src, Sinhala) }, Preset("m4a"), _dir,
            new() { SampleRate = 44100, Channels = AudioChannels.Stereo, KeepMetadata = false }, encoding);
        var q = Queue();
        Assert.Equal(44100, q.Jobs[1].Audio!.SampleRate);
        q.Start(); await Done(q);
        Assert.All(q.Jobs, j => Assert.Equal(QueueStatus.Completed, j.Status));
        Assert.Equal(new int?[] { 1, 3 }, _engine.Runs.Select(r => r.AudioStream).ToArray());
        var args = string.Join(" ", FfmpegEngine.Arguments("in", "out", _engine.Runs[0]));
        Assert.Contains("-map 0:1 -vn -sn -dn", args);
        Assert.Contains("-b:a 128k", args);
        Assert.Contains("-ac 2", args);
        Assert.Contains("-ar 44100", args);
        Assert.Contains("-map_metadata -1", args);
        Assert.DoesNotContain("0:a:0", args);
    }

    [Fact] public async Task AChangedFileNeverYieldsADifferentTrack()
    {
        var q = Queue();
        q.AddExtraction(new[] { (Source(), Sinhala) }, Preset("mp3"), _dir, new());
        _engine.Source = Film with { AudioTracks = new[] { English, Sinhala with { Language = "tam" } } };
        q.Start(); await Done(q);
        Assert.Equal(QueueStatus.Failed, q.Jobs[0].Status);
        Assert.Empty(_engine.Runs);
    }

    [Fact] public async Task EngineFailureLeavesNoOutput()
    {
        var q = Queue(); _engine.Fail = true;
        q.AddExtraction(new[] { (Source(), Sinhala) }, Preset("flac"), _dir, new());
        q.Start(); await Done(q);
        Assert.Equal(QueueStatus.Failed, q.Jobs[0].Status);
        Assert.False(File.Exists(q.Jobs[0].Output));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact] public void OldQueuedJobsStillMapTheFirstAudioStream()
    {
        var src = Source();
        File.WriteAllText(Path.Combine(_dir, "conversion-queue.json"),
            $$"""[{"Id":"old","Source":{{System.Text.Json.JsonSerializer.Serialize(src)}},"Output":{{System.Text.Json.JsonSerializer.Serialize(src + ".mp3")}},"PresetId":"mp3","Status":"Queued"}]""");
        var job = Assert.Single(Queue().Jobs);
        Assert.Null(job.Audio);
        Assert.Contains("-vn -map 0:a:0 -sn -dn", string.Join(" ", FfmpegEngine.Arguments(src, "out", Preset("mp3"))));
    }

    [Fact] public void RulesRejectImpossibleSettingsAndNeverUpmix()
    {
        Assert.NotNull(AudioRules.Validate(Options(Sinhala) with { SampleRate = 96000 }, Preset("mp3")));
        Assert.NotNull(AudioRules.Validate(Options(Sinhala) with { SampleRate = 44100 }, Preset("opus")));
        Assert.NotNull(AudioRules.Validate(new(), Preset("mp3")));
        Assert.NotNull(AudioRules.Validate(Options(Sinhala), Preset("mp4")));
        var mono = Sinhala with { Channels = 1 };
        var plan = AudioRules.Plan(Preset("flac"), Options(mono) with { Channels = AudioChannels.Stereo }, mono, Film, false);
        Assert.DoesNotContain("-ac", plan.Preset.Args);
        var strict = AudioRules.Plan(Preset("ogg"), Options(mono) with { SampleRate = 22050 }, mono, Film, true);
        Assert.NotNull(strict.Error);
        var lowered = AudioRules.Plan(Preset("ogg"), Options(mono) with { SampleRate = 22050 }, mono, Film, false);
        Assert.Contains("64k", lowered.Preset.Args);
    }

    [Fact] public void FormatsNeedBothEncoderAndMuxer()
    {
        var caps = new EngineCapabilities(new HashSet<string> { "libopus", "libvorbis" }, new HashSet<string> { "opus", "mp3" });
        Assert.Equal(new[] { "opus" }, ConversionPresets.Available(caps).Where(p => !p.IsCopy).Select(p => p.Id).ToArray());
    }

    // ---- real FFmpeg, skipped quietly when it is not installed ----

    private static async Task<bool> Ffmpeg(params string[] args)
    {
        var folder = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .FirstOrDefault(f => File.Exists(Path.Combine(f, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")));
        if (folder == null) return false;
        var psi = new ProcessStartInfo(Path.Combine(folder, "ffmpeg")) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        return p.ExitCode == 0;
    }

    [Fact] public async Task RealMultitrackFileExtractsEveryTrackInEveryFormat()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        var cover = Path.Combine(_dir, "c.jpg");
        var src = Path.Combine(_dir, "multi.mkv");
        Assert.True(await Ffmpeg("-v", "error", "-f", "lavfi", "-i", "color=s=64x64", "-frames:v", "1", cover));
        Assert.True(await Ffmpeg("-v", "error",
            "-f", "lavfi", "-i", "testsrc=s=160x120:d=3", "-f", "lavfi", "-i", "sine=f=300:d=3", "-f", "lavfi", "-i", "sine=f=900:d=3",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=5.1(side):d=3",
            "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "mpeg4", "-c:a", "aac", "-t", "3",
            "-metadata", "title=Movie", "-metadata", "artist=Somebody",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=Commentary", "-metadata:s:a:1", "language=sin",
            "-disposition:a:0", "0", "-disposition:a:1", "default",
            "-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg", src));

        var probe = (await engine.ProbeAsync(src, default))!;
        Assert.Equal(new[] { 1, 2, 3 }, probe.AudioTracks.Select(t => t.Index).ToArray());
        Assert.Equal(new[] { "eng", "sin", null }, probe.AudioTracks.Select(t => t.Language).ToArray());
        Assert.Equal("Commentary", probe.AudioTracks[0].Title);
        Assert.Equal(new[] { false, true, false }, probe.AudioTracks.Select(t => t.IsDefault).ToArray());

        var caps = await engine.GetCapabilitiesAsync(default);
        var service = new ConversionService(engine);
        foreach (var preset in ConversionPresets.Available(caps).Where(AudioRules.IsAudioFormat))
            foreach (var t in probe.AudioTracks)
            {
                var output = Path.Combine(_dir, AudioRules.OutputStem(src, t) + preset.Extension);
                var r = await service.ConvertAsync(new(src, output, preset) { Audio = Options(t) }, null, default);
                Assert.True(r.State == ConversionState.Completed, $"{preset.Id} track {t.Track}: {r.Message}");
                var got = (await engine.ProbeAsync(output, default))!;
                Assert.False(got.HasVideo);
                Assert.Single(got.AudioTracks);
            }
    }

    [Fact] public async Task RealCoverArtAndTagsSurviveOrAreReported()
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        var cover = Path.Combine(_dir, "c.jpg");
        var src = Path.Combine(_dir, "song.mp3");
        Assert.True(await Ffmpeg("-v", "error", "-f", "lavfi", "-i", "color=s=64x64", "-frames:v", "1", cover));
        Assert.True(await Ffmpeg("-v", "error", "-f", "lavfi", "-i", "sine=d=2", "-i", cover, "-map", "0", "-map", "1", "-c:v", "copy",
            "-disposition:v", "attached_pic", "-metadata", "title=T", "-metadata", "artist=A", "-metadata", "album=Al", "-c:a", "libmp3lame", src));
        var probe = (await engine.ProbeAsync(src, default))!;
        foreach (var id in new[] { "mp3", "m4a", "flac", "opus", "ogg", "aac" })
        {
            var output = Path.Combine(_dir, "out_" + id + Preset(id).Extension);
            var r = await new ConversionService(engine).ConvertAsync(new(src, output, Preset(id)) { Audio = Options(probe.AudioTracks[0]) }, null, default);
            Assert.True(r.State == ConversionState.Completed, id + ": " + r.Message);
            var got = (await engine.ProbeAsync(output, default))!;
            Assert.Equal(AudioRules.ArtworkSupported(Preset(id)), got.HasCover);
            if (id == "aac") Assert.Contains("Metadata not kept: title, artist, album", r.Message);
            else Assert.DoesNotContain("Metadata not kept", r.Message);
        }
        var bare = Path.Combine(_dir, "bare.mp3");
        await new ConversionService(engine).ConvertAsync(new(src, bare, Preset("mp3"))
            { Audio = Options(probe.AudioTracks[0]) with { KeepMetadata = false, KeepArtwork = false } }, null, default);
        var none = (await engine.ProbeAsync(bare, default))!;
        Assert.False(none.HasCover);
        Assert.False(none.Tags.ContainsKey("title"));
    }
}
