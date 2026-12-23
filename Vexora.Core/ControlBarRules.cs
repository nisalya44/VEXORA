namespace Vexora.Core;

/// <summary>When the control bar hides itself: only in full screen, with the side panel closed, after the chosen idle time.</summary>
public static class ControlBarRules
{
    public const int DefaultSeconds = 10, MaxSeconds = 120;          // 0 = never hide

    public static int Clean(int seconds) => Math.Clamp(seconds, 0, MaxSeconds);

    /// <param name="busy">The pointer is on the bar, a button is held or a drop-down is open.</param>
    public static bool ShouldHide(bool fullscreen, bool panelOpen, double idleSeconds, int delaySeconds, bool busy) =>
        fullscreen && !panelOpen && !busy && delaySeconds > 0 && idleSeconds >= delaySeconds;
}
