using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class VisualizerTests
{
    private static float[] Sine(double hz, int rate = 44100) =>
        Enumerable.Range(0, SpectrumAnalyzer.Size).Select(i => (float)Math.Sin(2 * Math.PI * hz * i / rate)).ToArray();
    private static int Loudest(float[] a) => Array.IndexOf(a, a.Max());

    [Fact]
    public void BassMidAndTrebleLandInDifferentBands()
    {
        int At(double hz) { var s = new SpectrumAnalyzer(44100); s.Process(Sine(hz), 0.033f); return Loudest(s.Bands); }
        Assert.True(At(80) < At(1000));
        Assert.True(At(1000) < At(9000));
    }

    [Fact]
    public void SilenceStaysFlatAndBarsFallWhilePeaksHold()
    {
        var s = new SpectrumAnalyzer(44100);
        s.Process(new float[SpectrumAnalyzer.Size], 0.033f);
        Assert.True(s.Bands.Max() == 0);
        s.Process(Sine(1000), 0.033f);
        int i = Loudest(s.Bands);
        float top = s.Bands[i];
        s.Process(new float[SpectrumAnalyzer.Size], 0.1f);
        Assert.True(s.Bands[i] < top);
        Assert.True(s.Peaks[i] == top);
    }

    [Fact]
    public void BassHitRaisesBeat()
    {
        var s = new SpectrumAnalyzer(44100);
        s.Process(new float[SpectrumAnalyzer.Size], 0.033f);
        s.Process(Sine(60), 0.033f);
        Assert.True(s.Beat == 1);
    }

    [Fact]
    public void TimelineReturnsTheSamplesThatAreAudibleNow()
    {
        var t = new PcmTimeline(1000, 2);
        t.Write(Enumerable.Range(0, 1000).Select(i => (short)i).ToArray(), pts: 0);   // one second of audio
        var w = new float[10];
        Assert.True(t.Read(500_000, w));
        Assert.True(Math.Abs(w[9] * 32768 - 499) < 1);
        Assert.False(t.Read(5_000_000, w));          // long after the last sample
        t.Clear();
        Assert.False(t.Read(500_000, w));
    }

    [Fact]
    public void TimelineWrapsAround()
    {
        var t = new PcmTimeline(100, 1);
        for (int block = 0; block < 5; block++) t.Write(Enumerable.Range(block * 60, 60).Select(i => (short)i).ToArray(), block * 600_000L);
        var w = new float[20];
        Assert.True(t.Read(3_000_000, w));
        Assert.True(Math.Abs(w[19] * 32768 - 299) < 1);
    }

    [Fact]
    public void PlaylistOrderSkipsStopsAndNeverLoops()
    {
        Assert.True(PlaylistOrder.Next(4, 0, false, i => i != 1) == 2);
        Assert.True(PlaylistOrder.Next(4, 3, false, _ => true) == -1);
        Assert.True(PlaylistOrder.Next(4, 3, true, _ => true) == 0);
        Assert.True(PlaylistOrder.Next(4, 1, true, _ => false) == -1);
        Assert.True(PlaylistOrder.Next(0, -1, true, _ => true) == -1);
    }

    [Fact]
    public void EveryPaletteButThemeHasValidColours()
    {
        foreach (var p in Enum.GetValues<VisualizerPalette>())
        {
            var stops = VisualizerColors.Stops(p);
            Assert.True(p == VisualizerPalette.Theme ? stops.Length == 0 : stops.Length >= 2);
            Assert.True(stops.All(c => c.Length == 7 && c[0] == '#' && c[1..].All(Uri.IsHexDigit)));
        }
        Assert.True(new PlaybackSettings { VisualizerPalette = (VisualizerPalette)99 }.Sanitize().VisualizerPalette == VisualizerPalette.Theme);
    }

    [Fact]
    public void BassToneRaisesBassMoreThanTreble()
    {
        var s = new SpectrumAnalyzer(44100);
        s.Process(Sine(80), 0.033f);
        Assert.True(s.Bass > s.Treble);
    }

    [Fact]
    public void AudioOnlyDetection()
    {
        Assert.True(AudioMedia.IsAudioOnly("a.MP3", 1, 1, 0));       // cover art must not count as video
        Assert.False(AudioMedia.IsAudioOnly("a.mp4", 1, 1, 5000));
        Assert.False(AudioMedia.IsAudioOnly("a.mp4", 0, 1, 100));    // too early to know
        Assert.True(AudioMedia.IsAudioOnly("a.ogg", 0, 1, 1000));
    }

    [Fact]
    public void VisualizerSettingsDefaultOnAndRejectUnknownStyles()
    {
        var p = new PlaybackSettings { VisualizerStyle = (VisualizerStyle)9 }.Sanitize();
        Assert.True(p.VisualizerEnabled);
        Assert.True(p.VisualizerStyle == VisualizerStyle.Bars);
    }
}
