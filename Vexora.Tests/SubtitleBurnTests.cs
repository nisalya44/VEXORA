using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

/// <summary>Real encodes of generated clips. They return early when FFmpeg is not installed.</summary>
public sealed class SubtitleBurnTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-burntest-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder
    private readonly FfmpegEngine? _engine = FfmpegEngine.Find(Array.Empty<string>());

    private string P(string name) => Path.Combine(_dir, name);

    private static byte[] Run(params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var data = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(data);
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return data.ToArray();
    }

    /// <summary>Bright pixels in the frame at a time: zero on the black source unless a subtitle is drawn.</summary>
    private static int Lit(string video, double at) => Run("-i", video, "-ss", at.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "-").Count(x => x > 150);

    private string Video(string name = "v.mkv", params string[] extra)
    {
        Run(new[] { "-f", "lavfi", "-i", "color=c=black:s=640x360:r=25:d=4", "-f", "lavfi", "-i", "sine=d=4", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac" }
            .Concat(extra).Append(P(name)).ToArray());
        return P(name);
    }

    private string Srt(string name = "s.srt", string text = "HELLO VEXORA")
    {
        File.WriteAllText(P(name), $"1\n00:00:01,000 --> 00:00:02,000\n{text}\n");
        return P(name);
    }

    private async Task<(ConversionResult Result, string Output)> Burn(string video, string? file, int stream = 0, string ext = "mp4",
        double delay = 0, BurnStyle? style = null, bool keep = false, EncodingSettings? encoding = null)
    {
        var probe = (await _engine!.ProbeAsync(video, default))!;
        BurnFile? main = null, companion = null;
        var tracks = probe;
        if (file != null)
        {
            var read = BurnRules.ReadExternal(file);
            Assert.Null(read.Error);
            (main, companion) = (read.File, read.Companion);
            tracks = (await _engine.ProbeAsync(main!.Path, default))!;
            stream = tracks.Streams[0].Index;
        }
        var chosen = tracks.Streams.First(s => s.Index == stream);
        var output = P($"out-{Guid.NewGuid():N}.{ext}");
        var request = new ConversionRequest(video, output, BurnRules.Formats.First(f => f.Extension == "." + ext))
        {
            Encoding = new("t", "t", encoding ?? new EncodingSettings { Speed = EncodeSpeed.Fastest }),
            Burn = new BurnSettings { External = main, Companion = companion, Stream = stream, Codec = chosen.Codec, Language = file == null ? chosen.Language : null,
                SourceSize = new FileInfo(video).Length, DelaySeconds = delay, Style = style, KeepTrack = keep },
        };
        return (await new ConversionService(_engine).ConvertAsync(request, null, default), output);
    }

    [Theory]
    [InlineData("srt")]
    [InlineData("ass")]
    [InlineData("ssa")]
    [InlineData("vtt")]
    public async Task External_text_is_drawn_at_the_right_time(string kind)
    {
        if (_engine == null) return;
        var file = Srt();
        if (kind != "srt") { Run("-i", file, "-c:s", kind == "vtt" ? "webvtt" : "ass", P("s." + kind)); file = P("s." + kind); }
        var (r, o) = await Burn(Video(), file);
        Assert.Equal("", r.State == ConversionState.Completed ? "" : r.Message);
        Assert.True(Lit(o, 1.5) > 100);
        Assert.Equal(0, Lit(o, 0.5));
        Assert.Equal(0, Lit(o, 2.5));
    }

    [Theory]
    [InlineData(1.0, 2.5, 1.5)]
    [InlineData(-0.8, 0.5, 1.8)]
    public async Task Delay_moves_the_subtitle(double delay, double shown, double hidden)
    {
        if (_engine == null) return;
        var (r, o) = await Burn(Video(), Srt(), delay: delay);
        Assert.Equal(ConversionState.Completed, r.State);
        Assert.True(Lit(o, shown) > 100);
        Assert.Equal(0, Lit(o, hidden));
    }

    [Fact]
    public async Task Unicode_names_and_punctuation_in_paths_work()
    {
        if (_engine == null) return;
        var (r, o) = await Burn(Video("my 'video', [1].mkv"), Srt("උපසිරැසි it's [a] 100%, ok;.srt", "ආයුබෝවන් Hello"));
        Assert.Equal(ConversionState.Completed, r.State);
        Assert.True(Lit(o, 1.5) > 50);
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task The_chosen_embedded_track_is_burned_and_removed(string ext)
    {
        if (_engine == null) return;
        var empty = P("late.srt");
        File.WriteAllText(empty, "1\n00:00:03,000 --> 00:00:03,500\nLATE\n");
        Video("base.mkv");
        Run("-i", P("base.mkv"), "-i", empty, "-i", Srt(), "-map", "0", "-map", "1", "-map", "2", "-c", "copy",
            "-metadata:s:s:0", "language=sin", "-metadata:s:s:1", "language=eng", "-metadata", "title=Keep me", P("m.mkv"));
        var (r, o) = await Burn(P("m.mkv"), null, stream: 3, ext: ext);
        Assert.Equal("", r.State == ConversionState.Completed ? "" : r.Message);
        Assert.True(Lit(o, 1.5) > 100);
        Assert.Equal(0, Lit(o, 3.2));
        var made = (await _engine.ProbeAsync(o, default))!;
        var left = made.Streams.Where(s => s.Type == MediaStreamType.Subtitle).ToList();
        Assert.Equal(1, left.Count);
        Assert.Equal("sin", left[0].Language);
        Assert.Equal("aac", made.Streams.First(s => s.Type == MediaStreamType.Audio).Codec);
        Assert.Equal("Keep me", made.Tags["title"]);
    }

    [Fact]
    public async Task A_custom_style_changes_colour_and_position()
    {
        if (_engine == null) return;
        var (r, o) = await Burn(Video(), Srt(text: "<font color=\"#000000\">HELLO</font>"), style: new BurnStyle { Alignment = 8, Size = 30 });
        Assert.Equal(ConversionState.Completed, r.State);
        var frame = Run("-i", o, "-ss", "1.5", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "-");
        Assert.True(frame.Take(640 * 120).Count(x => x > 150) > 100);       // white, at the top
        Assert.Equal(0, frame.Skip(640 * 240).Count(x => x > 150));
    }

    [Fact]
    public async Task Original_ass_styling_is_preserved()
    {
        if (_engine == null) return;
        Run("-i", Srt(), "-c:s", "ass", P("top.ass"));
        File.WriteAllText(P("top.ass"), File.ReadAllText(P("top.ass")).Replace(",,HELLO", ",,{\\an8}HELLO"));
        var (r, o) = await Burn(Video(), P("top.ass"));
        Assert.Equal(ConversionState.Completed, r.State);
        var frame = Run("-i", o, "-ss", "1.5", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", "-");
        Assert.True(frame.Take(640 * 120).Count(x => x > 150) > 100);
        Assert.Equal(0, frame.Skip(640 * 240).Count(x => x > 150));
    }

    [Fact]
    public async Task A_non_zero_start_time_keeps_the_timing()
    {
        if (_engine == null) return;
        Video("base.mkv");
        Run("-i", P("base.mkv"), "-i", Srt(), "-c", "copy", "-output_ts_offset", "100", P("shifted.mkv"));
        var (r, o) = await Burn(P("shifted.mkv"), null, stream: 2);
        Assert.Equal("", r.State == ConversionState.Completed ? "" : r.Message);
        Assert.True(Lit(o, 1.5) > 100);
        Assert.Equal(0, Lit(o, 0.5));
    }

    [Theory]
    [InlineData(0.0, 1.5, 0.5)]
    [InlineData(1.0, 2.5, 1.5)]
    public async Task External_pgs_is_overlaid_with_its_own_timing(double delay, double shown, double hidden)
    {
        if (_engine == null) return;
        var (r, o) = await Burn(Video(), Sup(), delay: delay);
        Assert.Equal("", r.State == ConversionState.Completed ? "" : r.Message);
        Assert.True(Lit(o, shown) > 1000);
        Assert.Equal(0, Lit(o, hidden));
        Assert.Equal(0, Lit(o, shown + 1));
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("dvdsub")]
    [InlineData("dvbsub")]
    public async Task Embedded_picture_tracks_are_overlaid(string codec)
    {
        if (_engine == null) return;
        Video("base.mkv");
        Run("-i", P("base.mkv"), "-itsoffset", "1", "-i", Sup(), "-map", "0", "-map", "1", "-c", "copy", "-c:s", codec, P("b.mkv"));
        var (r, o) = await Burn(P("b.mkv"), null, stream: 2);
        Assert.Equal("", r.State == ConversionState.Completed ? "" : r.Message);
        Assert.True(Lit(o, 1.5) > 1000);
        Assert.Equal(0, Lit(o, 0.5));
    }

    [Fact]
    public async Task A_changed_subtitle_file_fails_and_leaves_nothing_behind()
    {
        if (_engine == null) return;
        var video = Video();
        var file = Srt();
        var read = BurnRules.ReadExternal(file);
        File.AppendAllText(file, "\n");
        var output = P("never.mp4");
        var r = await new ConversionService(_engine).ConvertAsync(new(video, output, BurnRules.Formats[0])
        {
            Encoding = new("t", "t", new()),
            Burn = new() { External = read.File, Stream = 0, Codec = "subrip", SourceSize = new FileInfo(video).Length },
        }, null, default);
        Assert.Equal(ConversionState.Failed, r.State);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_dir, "*.vxpart"));
    }

    [Fact]
    public void Missing_companions_and_bad_files_are_refused()
    {
        File.WriteAllText(P("a.idx"), "# VobSub index file");
        Assert.Contains(".sub", BurnRules.ReadExternal(P("a.idx")).Error!);
        File.WriteAllBytes(P("b.sub"), new byte[] { 0, 0, 1, 0xBA, 0 });
        Assert.Contains(".idx", BurnRules.ReadExternal(P("b.sub")).Error!);
        File.WriteAllBytes(P("c.srt"), new byte[] { 0x31, 0, 0x32 });
        Assert.NotNull(BurnRules.ReadExternal(P("c.srt")).Error);
        Assert.NotNull(BurnRules.ReadExternal(P("none.srt")).Error);
    }

    [Fact]
    public void A_burn_job_survives_the_queue_store()
    {
        var job = new ConversionJob { Id = "1", Source = P("v.mkv"), Output = P("o.mp4"), PresetId = "burn-mp4",
            Burn = new BurnSettings { Stream = 2, Codec = "ass", DelaySeconds = -1.5, Style = new(), External = new("x", 1, "00") } };
        new ConversionQueueStore(_dir).Save(new[] { job });
        Assert.Equal(job.Burn, new ConversionQueueStore(_dir).Load()[0].Burn);
    }

    /// <summary>A minimal PGS file: a white 200x40 block from 1 s to 2 s.</summary>
    private string Sup()
    {
        var file = new List<byte>();
        static byte[] W(int v) => new[] { (byte)(v >> 8), (byte)v };
        void Segment(double at, byte type, IEnumerable<byte> body)
        {
            var data = body.ToArray();
            uint pts = (uint)(at * 90000);
            file.AddRange(new byte[] { (byte)'P', (byte)'G', (byte)(pts >> 24), (byte)(pts >> 16), (byte)(pts >> 8), (byte)pts, 0, 0, 0, 0, type });
            file.AddRange(W(data.Length));
            file.AddRange(data);
        }
        byte[] size = W(640).Concat(W(360)).ToArray(), window = new byte[] { 1, 0 }.Concat(W(220)).Concat(W(290)).Concat(W(200)).Concat(W(40)).ToArray();
        var line = new byte[] { 0, 0xC0, 200, 1, 0, 0 };
        var rle = Enumerable.Repeat(line, 40).SelectMany(x => x).ToArray();
        Segment(1, 0x16, size.Concat(new byte[] { 0x10, 0, 0, 0x80, 0, 0, 1, 0, 0, 0, 0 }).Concat(W(220)).Concat(W(290)));
        Segment(1, 0x17, window);
        Segment(1, 0x14, new byte[] { 0, 0, 1, 235, 128, 128, 255 });
        Segment(1, 0x15, new byte[] { 0, 0, 0, 0xC0, 0 }.Concat(W(rle.Length + 4)).Concat(W(200)).Concat(W(40)).Concat(rle));
        Segment(1, 0x80, Array.Empty<byte>());
        Segment(2, 0x16, size.Concat(new byte[] { 0x10, 0, 1, 0, 0, 0, 0 }));
        Segment(2, 0x17, window);
        Segment(2, 0x80, Array.Empty<byte>());
        File.WriteAllBytes(P("p.sup"), file.ToArray());
        return P("p.sup");
    }
}
