using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class ControlBarRulesTests
{
    [Fact]
    public void HidesOnlyInFullScreenWithThePanelClosedAfterTheDelay()
    {
        Assert.True(ControlBarRules.ShouldHide(true, false, 10, 10, false));
        Assert.False(ControlBarRules.ShouldHide(true, false, 9.9, 10, false));
        Assert.False(ControlBarRules.ShouldHide(false, false, 60, 10, false));
        Assert.False(ControlBarRules.ShouldHide(true, true, 60, 10, false));
        Assert.False(ControlBarRules.ShouldHide(true, false, 60, 10, true));
        Assert.False(ControlBarRules.ShouldHide(true, false, 60, 0, false));   // "never"
    }

    [Fact]
    public void DelayDefaultsToTenSecondsAndIsClamped()
    {
        Assert.Equal(10, new PlaybackSettings().Sanitize().ControlsHideSeconds);
        Assert.Equal(0, new PlaybackSettings { ControlsHideSeconds = -4 }.Sanitize().ControlsHideSeconds);
        Assert.Equal(120, new PlaybackSettings { ControlsHideSeconds = 999 }.Sanitize().ControlsHideSeconds);
    }

    [Fact]
    public void HideShortcutIsC() => Assert.Equal("C", ShortcutActions.Find("ToggleControls")!.Default);
}

public class SeekSettingsTests
{
    [Fact]
    public void ArrowsSeekTenAndShiftArrowsSeekFive()
    {
        var p = new PlaybackSettings().Sanitize();
        Assert.Equal(10, p.SeekForwardSeconds);
        Assert.Equal(5, p.ShortSeekForwardSeconds);
        Assert.Equal(5, p.ShortSeekBackwardSeconds);
        Assert.Equal("Shift+Right", ShortcutActions.Find("SeekForwardShort")!.Default);
        Assert.Equal("Shift+Left", ShortcutActions.Find("SeekBackwardShort")!.Default);
        Assert.Equal(1, new PlaybackSettings { ShortSeekForwardSeconds = 0 }.Sanitize().ShortSeekForwardSeconds);
    }
}

public class ClockTests
{
    [Fact]
    public void ShowsTotalOrTimeLeft()
    {
        Assert.Equal("00:01:49 / 00:04:47", TimeFormat.Clock(109_600, 287_200, false));
        Assert.Equal("00:01:49 / -00:02:58", TimeFormat.Clock(109_600, 287_200, true));
        Assert.Equal("00:00:00 / 00:00:00", TimeFormat.Clock(0, 0, true));
    }
}
