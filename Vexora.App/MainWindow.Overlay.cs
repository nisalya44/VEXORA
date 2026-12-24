using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
namespace Vexora.App;

// The video and the visualizer are drawn in LibVLCSharp's own overlay window, which is owned by whichever window hosts the
// VideoView. Changing that owner does not reliably update the Windows stacking order, so the overlay could keep the mini
// player's "always on top" style after returning (covering other apps), or stay underneath a pinned mini player (black box).
public partial class MainWindow
{
    private Window? _overlayHooked;

    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTop = IntPtr.Zero, HwndTopmost = new(-1), HwndNotTopmost = new(-2);
    [DllImport("user32.dll", EntryPoint = "SetWindowPos")] private static extern bool Restack(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private static void Restack(Window window, IntPtr after)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero) Restack(hwnd, after, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>Gives the overlay the same stacking as the window it sits on, and keeps dialogs such as Preferences above it.</summary>
    private void SyncOverlayOrder()
    {
        if (Window.GetWindow(Overlay) is not { } overlay || ReferenceEquals(overlay, this)) return;
        if (!ReferenceEquals(overlay, _overlayHooked))
        {
            _overlayHooked = overlay;
            overlay.Activated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RaiseDialogs));
        }
        bool pinned = _miniActive && _mini is { Topmost: true };
        Restack(overlay, pinned ? HwndTopmost : HwndNotTopmost);
        if (_miniActive) Restack(overlay, HwndTop);
        RaiseDialogs();
    }

    private void RaiseDialogs()
    {
        var overlay = Window.GetWindow(Overlay);
        foreach (Window dialog in OwnedWindows)
            if (!ReferenceEquals(dialog, overlay) && !ReferenceEquals(dialog, _mini) && dialog.IsVisible && dialog.WindowState != WindowState.Minimized)
                Restack(dialog, HwndTop);
    }
}
