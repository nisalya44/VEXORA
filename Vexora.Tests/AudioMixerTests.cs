using System.Text.Json;
using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class AudioMixerTests
{
    private static AudioMixerSettings Swapped()
    {
        var m = new AudioMixerSettings();
        m.Routing[(int)Speaker.FrontLeft] = (int)Speaker.FrontRight;
        m.Routing[(int)Speaker.FrontRight] = (int)Speaker.FrontLeft;
        return m;
    }

    [Fact]
    public void DefaultsForceNothing()
    {
        var m = new AudioMixerSettings();
        Assert.Equal((int)ChannelMode.Original, m.ChannelMode);
        Assert.False(m.HasCustomRouting);
        Assert.Empty(m.RemapArguments());
        Assert.Empty(new EngineSettings().StartupArguments(m));
    }

    [Fact]
    public void OldSettingsFileGetsDefaults()
    {
        var s = JsonSerializer.Deserialize<AppSettings>("{\"SchemaVersion\":5}")!.Sanitize();
        Assert.Equal(0, s.AudioMixer.ChannelMode);
        Assert.False(s.AudioMixer.HasCustomRouting);
    }

    [Fact]
    public void SettingsSurviveCloneAndBackup()
    {
        var s = new AppSettings { AudioMixer = Swapped() };
        s.AudioMixer.ChannelMode = (int)ChannelMode.Left;
        Assert.Equal(s.AudioMixer.Routing, s.Clone().AudioMixer.Routing);
        Assert.True(PreferencesBackup.TryImport(PreferencesBackup.Export(s, "test"), new AppSettings(), out var r, out _, out _));
        Assert.Equal((int)ChannelMode.Left, r!.AudioMixer.ChannelMode);
        Assert.Equal(s.AudioMixer.Routing, r.AudioMixer.Routing);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    [InlineData(99)]
    public void InvalidChannelModeIsReset(int mode) =>
        Assert.Equal(0, new AudioMixerSettings { ChannelMode = mode }.Sanitize().ChannelMode);

    [Fact]
    public void InvalidMappingsAreReplaced()
    {
        var m = Swapped();
        m.Routing[1] = 9; m.Routing[3] = -1;
        m.Sanitize();
        Assert.Equal(1, m.Routing[1]);
        Assert.Equal(3, m.Routing[3]);
        Assert.Equal(2, m.Routing[0]);
        Assert.Equal(AudioMixerSettings.Identity(), new AudioMixerSettings { Routing = new[] { 1, 2 } }.Sanitize().Routing);
        Assert.Equal(AudioMixerSettings.Identity(), new AudioMixerSettings { Routing = null! }.Sanitize().Routing);
    }

    [Fact]
    public void CustomRoutingProducesVlcOptions()
    {
        var a = Swapped().RemapArguments();
        Assert.Equal(10, a.Count);
        Assert.Contains("--aout-remap-channel-left=2", a);
        Assert.Contains("--aout-remap-channel-right=0", a);
        Assert.Contains("--aout-remap-channel-lfe=8", a);
        Assert.Contains("--aout-remap-normalize", a);
    }

    [Fact]
    public void NormalizeCanBeTurnedOff()
    {
        var m = Swapped(); m.Normalize = false;
        Assert.Contains("--no-aout-remap-normalize", m.RemapArguments());
    }

    [Fact]
    public void RoutingSharesTheFilterListWithNormvol()
    {
        var a = new EngineSettings { NormalizeVolume = true, TimeStretch = false }.StartupArguments(Swapped());
        Assert.Equal("--audio-filter=remap:normvol", Assert.Single(a, x => x.StartsWith("--audio-filter")));
        Assert.Contains("--no-audio-time-stretch", a);
        Assert.Contains("--norm-max-level=2", a);
    }

    [Fact]
    public void ResettingPreferencesStartsFromOriginal()
    {
        var current = new AppSettings { AudioMixer = Swapped() };
        current.ApplyPreferences(new AppSettings());
        Assert.False(current.AudioMixer.HasCustomRouting);
    }

    [Fact]
    public void MissingPluginIsDetected() => Assert.False(AudioMixerSettings.RemapPluginExists(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())));
}
