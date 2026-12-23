using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class AbRepeatTests
{
    private const long Len = 60_000;

    private static AbRepeat Loop(long a = 10_000, long b = 20_000)
    {
        var l = new AbRepeat();
        l.SetA(a, Len); l.SetB(b, Len);
        return l;
    }

    [Fact] public void SetsAThenB()
    {
        var l = new AbRepeat();
        Assert.Equal(AbResult.NeedsA, l.SetB(5000, Len));
        Assert.Equal(AbResult.ASet, l.SetA(5000, Len));
        Assert.False(l.Active);
        Assert.Equal(AbResult.BSet, l.SetB(9000, Len));
        Assert.True(l.Active);
    }

    [Theory]
    [InlineData(4000, AbResult.BeforeA)]
    [InlineData(5000, AbResult.BeforeA)]
    [InlineData(5999, AbResult.TooShort)]
    public void RefusesBadB(long b, AbResult expected)
    {
        var l = new AbRepeat(); l.SetA(5000, Len);
        Assert.Equal(expected, l.SetB(b, Len));
        Assert.Null(l.B);
    }

    [Fact] public void ReplacesPointsAndKeepsOldOnBadInput()
    {
        var l = Loop();
        Assert.Equal(AbResult.ASet, l.SetA(12_000, Len));
        Assert.Equal(AbResult.BSet, l.SetB(18_000, Len));
        Assert.Equal(AbResult.BeforeA, l.SetA(30_000, Len));
        Assert.Equal((12_000L, 18_000L), (l.A!.Value, l.B!.Value));
    }

    [Fact] public void NearTheEnd()
    {
        var l = new AbRepeat(); l.SetA(10_000, Len); l.SetB(Len, Len);
        Assert.Equal(Len - AbRepeat.EndMarginMs, l.B);
        Assert.Equal(AbResult.TooShort, new AbRepeat().SetA(Len - 500, Len));
    }

    [Fact] public void Clears()
    {
        var l = Loop();
        Assert.True(l.Clear()); Assert.False(l.Clear()); Assert.False(l.Active);
        Assert.False(l.Tick(30_000, 1, true, 0));
    }

    [Theory]
    [InlineData(0.5)] [InlineData(1)] [InlineData(2)]
    public void RepeatsManyTimesOncePerPass(double rate)
    {
        var l = Loop(10_000, 13_000);
        double pos = 10_000; int seeks = 0;
        for (long now = 0; now < 60_000; now += 66)
        {
            long reported = (long)pos / 250 * 250;              // the engine reports coarse times
            if (l.Tick(reported, rate, true, now)) { seeks++; Assert.InRange(pos, 12_600, 13_400); pos = 10_000; }
            pos += 66 * rate;
        }
        Assert.InRange(seeks, (int)(60_000 * rate / 3500) - 1, (int)(60_000 * rate / 2900) + 1);
    }

    [Fact] public void StaleTimeAfterSeekDoesNotSeekAgainUntilRetry()
    {
        var l = Loop();
        Assert.True(l.Tick(20_000, 1, true, 0));
        for (long now = 66; now < 1500; now += 66) Assert.False(l.Tick(20_000, 1, true, now));
        Assert.True(l.Tick(20_000, 1, true, 1600));
    }

    [Fact] public void PauseAndResumeKeepTheLoop()
    {
        var l = Loop();
        Assert.False(l.Tick(19_900, 1, false, 0));
        Assert.False(l.Tick(19_900, 1, false, 10_000));      // paused time is never extrapolated
        Assert.False(l.Tick(19_900, 1, true, 10_050));
        Assert.True(l.Tick(19_900, 1, true, 10_200));
    }

    [Theory]
    [InlineData(15_000, false)] [InlineData(9_700, false)] [InlineData(20_300, false)]
    [InlineData(5_000, true)] [InlineData(25_000, true)]
    public void ManualSeek(long target, bool cleared)
    {
        var l = Loop();
        Assert.Equal(cleared, l.OnUserSeek(target));
        Assert.Equal(!cleared, l.Active);
    }

    [Fact] public void SeekingWithOnlyAKeepsIt()
    {
        var l = new AbRepeat(); l.SetA(10_000, Len);
        Assert.False(l.OnUserSeek(40_000));
        Assert.Equal(10_000, l.A);
    }

    [Fact] public void DefaultShortcutsAreUnique()
    {
        var keys = ShortcutActions.All.Select(a => a.Default).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(keys, k => Assert.True(ShortcutGesture.TryNormalize(k, out _, out _)));
    }

    [Fact] public void SavedShortcutWinsOverNewDefault()
    {
        var s = new ShortcutSettings { Bindings = new() { ["Stop"] = "Shift+L" } }.Sanitize();
        Assert.Equal("Shift+L", s.Get("Stop"));
        Assert.Equal("", s.Get("LoopClear"));
    }
}
