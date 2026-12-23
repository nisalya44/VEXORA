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
