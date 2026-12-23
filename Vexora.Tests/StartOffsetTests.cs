using System.Diagnostics;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class StartOffsetTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-offset-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private static void Run(params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Theory]
    [InlineData("mkv", "mp4")]
    [InlineData("mkv", "mkv")]
    [InlineData("mkv", "mp3")]
    [InlineData("webm", "mp4")]
    public async Task A_file_that_starts_late_converts(string from, string preset)
    {
        var engine = FfmpegEngine.Find(Array.Empty<string>());
        if (engine == null) return;
        var source = Path.Combine(_dir, "late." + from);
        Run("-f", "lavfi", "-i", "testsrc2=s=320x180:r=25:d=4", "-f", "lavfi", "-i", "sine=d=4", "-output_ts_offset", "100", source);
        var chosen = ConversionPresets.All.First(p => p.Id == preset);
        var output = Path.Combine(_dir, "out" + chosen.Extension);
        var result = await new ConversionService(engine).ConvertAsync(new(source, output, chosen), null, default);
        Assert.Equal("", result.State == ConversionState.Completed ? "" : result.Message);
    }

    [Fact]
    public void A_truncated_length_is_only_adjusted_for_matroska()
    {
        var probe = new SourceProbe(true, true, null, null, 104, "") { StartSeconds = 100 };
        Assert.Equal(104.0, probe.Played(104));
        Assert.Equal(4.0, (probe with { IsMatroska = true }).Played(104));
    }
}
