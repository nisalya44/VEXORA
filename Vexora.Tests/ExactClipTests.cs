using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ExactClipTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vxexact").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string P(string name) => Path.Combine(_dir, name);

    private static ConversionPreset C(string id) => RemuxRules.Containers.First(p => p.Id == id);
    private static readonly EncodingSelection Std = new("standard", "Standard", new EncodingSettings { Speed = EncodeSpeed.Fastest, Quality = 18 });
    private static readonly MediaStreamInfo V = new(0, MediaStreamType.Video, "h264") { FrameRate = 25 };
    private static readonly MediaStreamInfo A = new(1, MediaStreamType.Audio, "aac");
    private static readonly SourceProbe Film = new(true, true, 20, 20, 20, "") { Streams = new[] { V, A } };

    [Fact] public void SteppingUsesRealFrameTimes()
    {
        var times = new[] { 0, 1001 / 30000.0, 2002 / 30000.0, 0.2 };       // the last gap is uneven
        Assert.Equal(0.033, ExactClipRules.Step(times, 0, 1)!.Value, 1e-9);
        Assert.Equal(0.066, ExactClipRules.Step(times, 0.033, 1)!.Value, 1e-9);
        Assert.Equal(0.2, ExactClipRules.Step(times, 0.066, 1)!.Value, 1e-9);
        Assert.Equal(0.033, ExactClipRules.Step(times, 0.066, -1)!.Value, 1e-9);
        Assert.Null(ExactClipRules.Step(times, 0, -1));
    }

    [Fact] public void UnsupportedChoicesAreRefusedNotDropped()
    {
        var s = Std.Settings;
        Assert.NotNull(ExactClipRules.WhyNot(C("remux-webm"), V, s, ClipAudioCodec.Opus));      // H.264 in WebM
        Assert.NotNull(ExactClipRules.WhyNot(C("remux-mp4"), new(2, MediaStreamType.Subtitle, "hdmv_pgs_subtitle"), s, ClipAudioCodec.Aac));
        Assert.NotNull(ExactClipRules.WhyNot(C("remux-mkv"), A with { Channels = 6 }, s, ClipAudioCodec.Mp3));
        Assert.Null(ExactClipRules.WhyNot(C("remux-mp4"), new(2, MediaStreamType.Subtitle, "subrip"), s, ClipAudioCodec.Aac));
    }

    [Fact] public void ModeAndSettingsPersistAndStayIndependent()
    {
        File.WriteAllText(P("film.mkv"), "s");
        ConversionQueueService Q() => new(new ConversionQueueStore(_dir), () => null, _ => long.MaxValue);
        var q = Q();
        Assert.Null(q.AddClip(P("film.mkv"), Film, new[] { V, A }, C("remux-mkv"), _dir, "a", new(1, 3)).Error);
        Assert.Null(q.AddClip(P("film.mkv"), Film, new[] { V, A }, C("remux-mkv"), _dir, "b", new(1, 3), exact: Std, audioCodec: ClipAudioCodec.Opus).Error);
        Assert.NotNull(q.AddClip(P("film.mkv"), Film, new[] { V, A }, C("remux-mkv"), _dir, "c", new(1, 3), exact: Std, audioCodec: ClipAudioCodec.Opus).Error);
        var jobs = Q().Jobs;
        Assert.False(jobs[0].Remux!.FrameAccurate);
        Assert.Null(jobs[0].Encoding);
        Assert.True(jobs[1].Remux!.FrameAccurate);
        Assert.Equal(ClipAudioCodec.Opus, jobs[1].Remux!.AudioCodec);
        Assert.Equal(Std, jobs[1].Encoding);
    }

    private static string Tool(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-v", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return text;
    }

    /// <summary>Each frame's brightness encodes its number, so the decoded output says which frames it holds.</summary>
    private void Source(FfmpegEngine e, string name, string rate, params string[] extra) => Tool(e.Location, new[]
    {
        "-f", "lavfi", "-i", $"color=s=64x64:r={rate}:d=12,format=yuv420p,geq=lum='16+4*mod(N,50)':cb=128:cr=128",
        "-f", "lavfi", "-i", "sine=d=12", "-c:v", "libx264", "-qp", "0", "-g", "100", "-c:a", "aac",
    }.Concat(extra).Append(P(name)).ToArray());

    private int[] Frames(FfmpegEngine e, string file)
    {
        Tool(e.Location, "-y", "-i", file, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "gray", P("raw"));
        var bytes = File.ReadAllBytes(P("raw"));
        var full = new int[bytes.Length / 4096];
        // Decoded gray is full range: undo that to recover the frame number modulo 50.
        for (int i = 0; i < full.Length; i++) full[i] = (int)Math.Round(bytes[i * 4096] * 219.0 / 255 / 4);
        return full;
    }

    private async Task<ConversionResult> Cut(FfmpegEngine e, string from, string to, string id, double start, double end,
        EncodingSelection? encoding = null, ClipAudioCodec audio = ClipAudioCodec.Aac)
    {
        var probe = (await e.ProbeAsync(P(from), default))!;
        var streams = probe.Streams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio).Select(RemuxStreamPick.From).ToArray();
        var settings = new RemuxSettings { Streams = streams, Clip = new(start, end), FrameAccurate = true, AudioCodec = audio };
        return await new ConversionService(e).ConvertAsync(new(P(from), P(to), C(id)) { Remux = settings, Encoding = encoding ?? Std }, null, default);
    }

    private async Task Check(FfmpegEngine e, string from, string id, double fps, long first, long end, ClipAudioCodec audio = ClipAudioCodec.Aac,
        EncodingSelection? encoding = null)
    {
        var to = $"out_{Guid.NewGuid():N}{C(id).Extension}";
        // Times count from the start of the file; the video can begin a few milliseconds after it.
        var probe = (await e.ProbeAsync(P(from), default))!;
        double offset = Math.Max(0, probe.Streams[0].StartSeconds!.Value - probe.StartSeconds);
        double Time(long n) => Math.Floor((offset + n / fps) * 1000 + 1e-6) / 1000;
        var r = await Cut(e, from, to, id, Time(first), Time(end), encoding, audio);
        var label = $"{from}>{id} {first}-{end}: {r.Message}";
        Assert.True(r.State == ConversionState.Completed, label);
        var frames = Frames(e, P(to));
        Assert.True(frames.Length == end - first, label + " count " + frames.Length);
        Assert.True(frames[0] == first % 50, label + " first " + frames[0]);
        Assert.True(frames[^1] == (end - 1) % 50, label + " last " + frames[^1]);
    }

    [Fact] public async Task RealFfmpegCutsOnExactFrames()
    {
        var e = FfmpegEngine.Find(Array.Empty<string>());
        if (e == null) return;
        foreach (var (rate, fps, name) in new[] { ("24", 24.0, "r24"), ("25", 25.0, "r25"), ("30000/1001", 30000.0 / 1001, "r2997"), ("60", 60.0, "r60") })
        {
            Source(e, name + ".mkv", rate);
            await Check(e, name + ".mkv", "remux-mkv", fps, 37, 101);
        }
        Tool(e.Location, "-i", P("r25.mkv"), "-c", "copy", P("a.mp4"));
        Tool(e.Location, "-i", P("r25.mkv"), "-c", "copy", P("a.ts"));
        Tool(e.Location, "-i", P("r25.mkv"), "-c", "copy", "-output_ts_offset", "3600", P("late.ts"));
        Tool(e.Location, "-i", P("r25.mkv"), "-c", "copy", "-output_ts_offset", "500", P("late.mkv"));
        foreach (var from in new[] { "a.mp4", "a.ts", "late.ts", "late.mkv" })
        foreach (var to in new[] { "remux-mkv", "remux-mp4", "remux-mov", "remux-ts" })
            await Check(e, from, to, 25, 137, 210);
        await Check(e, "a.mp4", "remux-mkv", 25, 0, 30, ClipAudioCodec.Flac);
        await Check(e, "a.mp4", "remux-mp4", 25, 250, 300, ClipAudioCodec.Mp3);
        var preferHardware = Std with { Settings = Std.Settings with { Hardware = HardwarePolicy.PreferHardware } };
        await Check(e, "a.mp4", "remux-mp4", 25, 10, 60, encoding: preferHardware);
        var h265 = Std with { Settings = Std.Settings with { Codec = VideoCodec.H265 } };
        await Check(e, "a.mp4", "remux-mp4", 25, 10, 60, encoding: h265);

        // Requiring hardware fails clearly on a machine without it, and never falls back to copying.
        if ((await e.GetCapabilitiesAsync(default)).Hardware.Count == 0)
        {
            var hw = Std with { Settings = Std.Settings with { Hardware = HardwarePolicy.RequireHardware } };
            var r = await Cut(e, "a.mp4", "hw.mp4", "remux-mp4", 1, 2, hw);
            Assert.Equal(ConversionState.Failed, r.State);
            Assert.False(File.Exists(P("hw.mp4")));
        }
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact] public async Task RealFfmpegHandlesSubtitlesChaptersDelayedSoundAudioOnlyAndWebm()
    {
        var e = FfmpegEngine.Find(Array.Empty<string>());
        if (e == null) return;
        Source(e, "a.mkv", "25");
        File.WriteAllText(P("s.srt"), "1\n00:00:03,000 --> 00:00:04,000\nhello\n");
        File.WriteAllText(P("m.txt"), ";FFMETADATA1\ntitle=T\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=5000\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=5000\nEND=12000\n");
        Tool(e.Location, "-i", P("a.mkv"), "-i", P("s.srt"), "-i", P("m.txt"), "-map", "0", "-map", "1", "-map_metadata", "2", "-map_chapters", "2", "-c", "copy", P("full.mkv"));
        var probe = (await e.ProbeAsync(P("full.mkv"), default))!;
        foreach (var id in new[] { "remux-mkv", "remux-mp4" })
        {
            var to = "sub" + C(id).Extension;
            var settings = new RemuxSettings { Streams = probe.Streams.Select(RemuxStreamPick.From).ToArray(), Clip = new(2, 8), FrameAccurate = true };
            var r = await new ConversionService(e).ConvertAsync(new(P("full.mkv"), P(to), C(id)) { Remux = settings, Encoding = Std }, null, default);
            Assert.True(r.State == ConversionState.Completed, id + ": " + r.Message);
            var made = (await e.ProbeAsync(P(to), default))!;
            Assert.Equal(1, made.Streams.Count(s => s.Type == MediaStreamType.Subtitle));
            Assert.Equal(2, made.ChapterCount);
        }
        // Sound that begins two seconds after the picture stays that way.
        Tool(e.Location, "-i", P("a.mkv"), "-itsoffset", "2", "-i", P("a.mkv"), "-map", "0:v", "-map", "1:a", "-c", "copy", P("late.mkv"));
        var late = await Cut(e, "late.mkv", "late-out.mkv", "remux-mkv", 1, 5);
        Assert.True(late.State == ConversionState.Completed, late.Message);
        Tool(e.Location, "-i", P("a.mkv"), "-vn", "-c", "copy", P("a.m4a"));
        var sound = await Cut(e, "a.m4a", "sound.m4a.mp4", "remux-mp4", 2.5, 6);
        Assert.True(sound.State == ConversionState.Completed, sound.Message);
        if ((await e.GetCapabilitiesAsync(default)).Encoders.Contains("libsvtav1"))
        {
            var av1 = Std with { Settings = Std.Settings with { Codec = VideoCodec.Av1, Quality = 30 } };
            var web = await Cut(e, "a.mkv", "a.webm", "remux-webm", 1, 3, av1, ClipAudioCodec.Opus);
            Assert.True(web.State == ConversionState.Completed, web.Message);
        }
    }

    [Fact] public async Task RealFfmpegKeepsVariableFrameTiming()
    {
        var e = FfmpegEngine.Find(Array.Empty<string>());
        if (e == null) return;
        // 25 fps for four seconds, then every second frame is missing.
        Tool(e.Location, "-f", "lavfi", "-i", "testsrc=s=64x64:r=25:d=8", "-f", "lavfi", "-i", "sine=d=8",
            "-vf", "select='lt(t,4)+not(mod(n,2))'", "-fps_mode", "vfr", "-c:v", "libx264", "-c:a", "aac", P("v.mkv"));
        var r = await Cut(e, "v.mkv", "out.mp4", "remux-mp4", 3, 5);
        Assert.True(r.State == ConversionState.Completed, r.Message);
        var made = (await e.ProbeAsync(P("out.mp4"), default))!;
        Assert.Equal(25 + 13, (await e.FrameTimesAsync(P("out.mp4"), made, 0, 0, double.MaxValue, default)).Count, 1.0);
    }

    [Fact] public async Task RealFfmpegCancellationLeavesNothing()
    {
        var e = FfmpegEngine.Find(Array.Empty<string>());
        if (e == null) return;
        Source(e, "a.mkv", "25");
        var q = new ConversionQueueService(new ConversionQueueStore(_dir), () => e, _ => long.MaxValue);
        var probe = (await e.ProbeAsync(P("a.mkv"), default))!;
        var slow = Std with { Settings = Std.Settings with { Speed = EncodeSpeed.Slower, Resolution = VideoResolution.P2160 } };
        var (job, error) = q.AddClip(P("a.mkv"), probe, probe.Streams, C("remux-mkv"), _dir, "cut", new(0, 12), exact: slow);
        Assert.Null(error);
        q.Progressed += (id, p) => { if (p.State == ConversionState.Converting) q.Cancel(id); };
        q.Start();
        await q.Idle.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(QueueStatus.Cancelled, q.Find(job!.Id)!.Status);
        Assert.False(File.Exists(job.Output));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }
}
