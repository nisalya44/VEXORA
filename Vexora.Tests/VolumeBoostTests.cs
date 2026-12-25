using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class VolumeBoostTests
{
    [Theory]
    [InlineData(50, -6.02)] [InlineData(100, 0)] [InlineData(125, 1.94)] [InlineData(150, 3.52)] [InlineData(200, 6.02)]
    [InlineData(250, 7.96)] [InlineData(300, 9.54)] [InlineData(400, 12.04)] [InlineData(500, 13.98)]
    [InlineData(600, 15.56)] [InlineData(700, 16.90)] [InlineData(800, 18.06)]
    public void DecibelsMatchThePercentage(int percent, double db) => Assert.Equal(db, VolumeBoost.Decibels(percent), 2);

    [Fact]
    public void GainTextCoversMutedAndSigns()
    {
        Assert.Equal("Muted", VolumeBoost.GainText(0));
        Assert.Equal("0.00 dB", VolumeBoost.GainText(100));
        Assert.Equal("-6.02 dB", VolumeBoost.GainText(50));
        Assert.Equal("+6.02 dB", VolumeBoost.GainText(200));
    }

    [Theory]
    [InlineData(0, 0)] [InlineData(100, 100)] [InlineData(200, 126)] [InlineData(400, 159)] [InlineData(800, 200)]
    public void EngineValueForUserVolume(int user, int engine) => Assert.Equal(engine, VolumeBoost.ToEngine(user));

    [Fact]
    public void RealGainStaysCloseToTheShownGain()
    {
        for (int v = 10; v <= 800; v++)
            Assert.InRange(20 * Math.Log10(VolumeBoost.Gain(v)) - VolumeBoost.Decibels(v), -0.3, 0.3);
    }

    [Fact]
    public void LimitsFollowExtraLoud()
    {
        Assert.Equal(400, VolumeBoost.Clamp(650, extraLoud: false));
        Assert.Equal(650, VolumeBoost.Clamp(650, extraLoud: true));
        Assert.Equal(800, VolumeBoost.Clamp(9000, extraLoud: true));
        Assert.Equal(0, VolumeBoost.Clamp(-20, extraLoud: true));
        Assert.Equal(250, VolumeBoost.Clamp(250, extraLoud: true));      // turning it on keeps the volume
    }

    [Fact]
    public void SavedVolumeIsValidatedAndSurvivesAReload()
    {
        Assert.Equal(100, new PlaybackSettings().Sanitize().DefaultVolume);
        Assert.Equal(65, new PlaybackSettings { DefaultVolume = 65 }.Sanitize().DefaultVolume);
        Assert.Equal(400, new PlaybackSettings { DefaultVolume = 900 }.Sanitize().DefaultVolume);
        Assert.Null(new SessionState().Sanitize().Volume);
        Assert.Equal(400, new SessionState { Volume = 700 }.Sanitize().Volume);
        Assert.Equal(0, new SessionState { Volume = -5 }.Sanitize().Volume);
        var json = System.Text.Json.JsonSerializer.Serialize(new SessionState { ExtraLoud = true, Volume = 700 });
        var back = System.Text.Json.JsonSerializer.Deserialize<SessionState>(json)!.Sanitize();
        Assert.True(back.ExtraLoud);
        Assert.Equal(700, back.Volume);
    }
}
