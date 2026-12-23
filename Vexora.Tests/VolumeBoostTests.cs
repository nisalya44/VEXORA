using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class VolumeBoostTests
{
    [Theory]
    [InlineData(0, 0)] [InlineData(50, 50)] [InlineData(100, 100)] [InlineData(150, 114)]
    [InlineData(200, 126)] [InlineData(300, 144)] [InlineData(400, 158)]
    public void EngineValueForUserVolume(int user, int engine) => Assert.Equal(engine, VolumeBoost.ToEngine(user));

    [Theory]
    [InlineData(150, 1.5)] [InlineData(200, 2)] [InlineData(300, 3)] [InlineData(400, 4)]
    public void GainMatchesThePercentage(int user, double gain) => Assert.InRange(VolumeBoost.Gain(user), gain * 0.97, gain * 1.01);

    [Fact]
    public void ValuesOutsideTheRangeAreClamped()
    {
        Assert.Equal(0, VolumeBoost.ToEngine(-20));
        Assert.Equal(158, VolumeBoost.ToEngine(9000));
        Assert.Equal(400, VolumeBoost.Clamp(401));
    }

    [Fact]
    public void GainNeverPassesFourTimesAndNeverDropsAsVolumeRises()
    {
        double last = 0;
        for (int v = 100; v <= 400; v++)
        {
            double g = VolumeBoost.Gain(v);
            Assert.True(g >= last && g <= 4);
            last = g;
        }
    }

    [Fact]
    public void SavedVolumeKeepsOldValuesAndAcceptsBoost()
    {
        Assert.Equal(80, new PlaybackSettings().Sanitize().DefaultVolume);
        Assert.Equal(65, new PlaybackSettings { DefaultVolume = 65 }.Sanitize().DefaultVolume);
        Assert.Equal(400, new PlaybackSettings { DefaultVolume = 900 }.Sanitize().DefaultVolume);
        Assert.Null(new SessionState().Sanitize().Volume);          // upgraded settings: the default volume is used
        Assert.Equal(250, new SessionState { Volume = 250 }.Sanitize().Volume);
        Assert.Equal(0, new SessionState { Volume = -5 }.Sanitize().Volume);
    }
}

public class ExtraLoudTests
{
    [Fact]
    public void AddsToTheUsersCurveWithoutChangingIt()
    {
        var user = new EqSettings { Enabled = true, Preamp = 12 };
        user.Gains[5] = 19;
        var loud = ExtraLoud.Apply(user);
        Assert.Equal(20f, loud.Preamp);
        Assert.Equal(20f, loud.Gains[5]);      // clamped
        Assert.Equal(-8f, loud.Gains[0]);
        Assert.Equal(19f, user.Gains[5]);
    }

    [Fact]
    public void StartsFromFlatWhenTheEqualizerIsOff()
    {
        var off = new EqSettings { Enabled = false };
        off.Gains[0] = 10;
        Assert.Equal(-8f, ExtraLoud.Apply(off).Gains[0]);
        Assert.Equal(3f, ExtraLoud.Apply(null).Gains[5]);
    }
}
