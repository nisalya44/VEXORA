using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class MiniPlayerTests
{
    private static readonly PixelRect Work = new(0, 0, 1920, 1040);

    [Theory]
    [InlineData(100, 100)] [InlineData(3000, 100)] [InlineData(-2500, -900)] [InlineData(1900, 1030)]
    public void FitKeepsTheWindowOnScreen(double x, double y)
    {
        var r = MiniPlayerRules.Fit(new(x, y, x + 420, y + 260), Work);
        Assert.True(r.Left >= 0 && r.Top >= 0 && r.Right <= 1920 && r.Bottom <= 1040);
        Assert.Equal(420d, r.Width);
    }

    [Fact] public void FitShrinksAnOversizedWindow() => Assert.Equal(Work, MiniPlayerRules.Fit(new(-10, -10, 4000, 3000), Work));

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void ResizeKeepsTheAspectRatioAndAnchor(int edge)
    {
        var from = new PixelRect(100, 100, 700, 500);
        var r = MiniPlayerRules.KeepAspect(from, edge, 16d / 9, 12, 34, 320, 220);
        Assert.InRange((r.Width - 12) / (r.Height - 34), 1.77, 1.78);
        Assert.True(edge is 1 or 4 or 7 ? r.Right == 700 : r.Left == 100);
    }

    [Fact] public void ResizeRespectsTheMinimum()
    {
        var r = MiniPlayerRules.KeepAspect(new(0, 0, 50, 50), 8, 16d / 9, 12, 34, 320, 220);
        Assert.True(r.Width >= 319.9 && r.Height >= 219.9);
    }

    [Fact] public void MinimizingWithMiniPlayerVisibleDoesNotPause()
    {
        var p = new MinimizePause();
        Assert.Equal(MinimizeAction.None, p.Update(true, true, false, true, true));
    }

    [Fact] public void BothMinimizedPausesAndRestoringEitherResumes()
    {
        var p = new MinimizePause();
        Assert.Equal(MinimizeAction.Pause, p.Update(true, true, true, true, true));
        Assert.Equal(MinimizeAction.None, p.Update(true, true, true, false, true));
        Assert.Equal(MinimizeAction.Resume, p.Update(true, true, false, false, true));
    }

    [Fact] public void NeverResumesSomethingTheUserPaused()
    {
        var p = new MinimizePause();
        Assert.Equal(MinimizeAction.None, p.Update(true, false, false, false, true));
        Assert.Equal(MinimizeAction.None, p.Update(false, false, false, false, true));
    }

    [Fact] public void PreferenceOffNeverPauses() => Assert.Equal(MinimizeAction.None, new MinimizePause().Update(true, false, false, true, false));

    [Fact] public void OldAndBadSettingsAreSafe()
    {
        Assert.Equal(3, new PlaybackSettings { MiniPlayerHideSeconds = -4 }.Sanitize().MiniPlayerHideSeconds);
        Assert.True(new PlaybackSettings().MiniPlayerTopmost);
        var s = new SessionState { MiniPlayerWindow = new WindowBounds { Width = 5, Height = 5 } };
        s.Sanitize();
        Assert.Null(s.MiniPlayerWindow);
    }
}
