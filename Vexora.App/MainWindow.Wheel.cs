using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Vexora.Core;
namespace Vexora.App;

// Mouse wheel over the video and the control bar. The side panel is left alone so its lists scroll as usual.
public partial class MainWindow
{
    private const int WmMouseHWheel = 0x020E;               // tilt wheel / sideways touchpad swipe: WPF has no event for it
    private readonly WheelNotches _wheelY = new(), _wheelX = new();
    private readonly HashSet<HwndSource> _hooked = new();

    private void StartMouseWheel()
    {
        Overlay.MouseWheel += VerticalWheel;
        BottomBar.MouseWheel += VerticalWheel;
        Overlay.Loaded += (_, _) => HookSideWheel(Overlay);       // the video has its own window
        Loaded += (_, _) => HookSideWheel(this);
    }

    private void HookSideWheel(System.Windows.Media.Visual visual)
    {
        if (PresentationSource.FromVisual(visual) is HwndSource source && _hooked.Add(source)) source.AddHook(SideWheel);
    }

    private void VerticalWheel(object sender, MouseWheelEventArgs e)
    {
        // Over the progress bar the wheel always seeks, whatever it does elsewhere.
        var action = e.OriginalSource is TimelineBar ? WheelAction.Position : (WheelAction)_settings.Current.Playback.WheelVertical;
        if (action == WheelAction.Ignore) return;
        ApplyWheel(action, _wheelY.Add(e.Delta));
        e.Handled = true;
    }

    private IntPtr SideWheel(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmMouseHWheel || !(Overlay.IsMouseOver || BottomBar.IsMouseOver)) return IntPtr.Zero;
        var action = (WheelAction)_settings.Current.Playback.WheelHorizontal;
        if (action == WheelAction.Ignore) return IntPtr.Zero;
        int delta = unchecked((short)(wParam.ToInt64() >> 16));   // positive = to the right
        ApplyWheel(action, _wheelX.Add(delta));
        handled = true;
        return IntPtr.Zero;
    }

    private void ApplyWheel(WheelAction action, int steps)
    {
        if (steps == 0) return;
        if (!_hiddenByKey) ShowControlBar();                 // so the new volume or time can be seen in full screen
        if (action == WheelAction.Volume) { _vm.VolumeStepCommand.Execute((steps * 5).ToString()); return; }
        if (action == WheelAction.PositionReversed) steps = -steps;
        var playback = _settings.Current.Playback;
        _vm.SeekBy(steps * (steps > 0 ? playback.ShortSeekForwardSeconds : playback.ShortSeekBackwardSeconds));
    }
}
