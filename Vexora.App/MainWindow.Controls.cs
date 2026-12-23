using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Vexora.Core;
namespace Vexora.App;

// Auto-hiding control bar. The pointer is polled, because mouse events over the video arrive in LibVLCSharp's
// separate overlay window and are not dependable enough to measure idleness.
public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "GetCursorPos")] private static extern bool ReadCursor(out CursorPoint point);

    private readonly DispatcherTimer _barTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private CursorPoint _lastCursor;
    private long _lastActivity = Environment.TickCount64;
    private bool _barHidden, _hiddenByKey;

    private void StartControlBarWatch()
    {
        _barTimer.Tick += (_, _) => WatchControlBar();
        _barTimer.Start();
        Closed += (_, _) => _barTimer.Stop();
    }

    private void WatchControlBar()
    {
        var icon = (System.Windows.Media.Geometry)FindResource(_player.IsPlaying ? "IcoPause" : "IcoPlay");
        if (!ReferenceEquals(PlayIcon.Data, icon)) PlayIcon.Data = icon;
        // "Show controls in full screen" off: the bar stays away, but the pointer stays usable.
        if (WindowStyle == WindowStyle.None && !_vm.ShowPlaylist && !_settings.Current.Playback.Engine.ShowControlsInFullscreen)
        {
            if (!_barHidden) HideControlBar(byKey: false);
            Overlay.ClearValue(CursorProperty);
            return;
        }
        bool moved = false;
        if (ReadCursor(out var p))
        {
            moved = Math.Abs(p.X - _lastCursor.X) + Math.Abs(p.Y - _lastCursor.Y) > 3;
            if (moved) _lastCursor = p;
        }
        if (moved || Mouse.LeftButton == MouseButtonState.Pressed) { ShowControlBar(); return; }

        bool fullscreen = WindowStyle == WindowStyle.None;
        // An automatic hide is undone as soon as it no longer applies; a hide asked for with the key stays.
        if (_barHidden && !_hiddenByKey && (!fullscreen || _vm.ShowPlaylist)) { ShowControlBar(); return; }
        if (_barHidden) return;
        double idle = (Environment.TickCount64 - _lastActivity) / 1000.0;
        bool busy = BottomBar.IsMouseOver || Mouse.Captured != null;
        if (ControlBarRules.ShouldHide(fullscreen, _vm.ShowPlaylist, idle, _settings.Current.Playback.ControlsHideSeconds, busy)) HideControlBar(byKey: false);
    }

    // The "extended settings" button: the equalizer while music is on screen, otherwise video effects.
    private void ShowAdjustments(object s, RoutedEventArgs e)
    {
        if (AudioStage.Visibility == Visibility.Visible) ShowEqualizer(s, e); else OpenVideoEffects();
    }

    // Narrow windows: the right-hand controls drop to a second line instead of being cut off.
    private void FitControls(object s, SizeChangedEventArgs e)
    {
        var need = LeftKeys.DesiredSize.Width + TimeKeys.DesiredSize.Width + RightKeys.DesiredSize.Width;
        var wrap = need > ControlRow.ActualWidth;
        System.Windows.Controls.Grid.SetRow(RightKeys, wrap ? 1 : 0);
        System.Windows.Controls.Grid.SetColumn(RightKeys, wrap ? 0 : 3);
        System.Windows.Controls.Grid.SetColumnSpan(RightKeys, wrap ? 4 : 1);
        RightKeys.HorizontalAlignment = wrap ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        RightKeys.Margin = new Thickness(0, wrap ? 6 : 0, 0, 0);
    }

    private void ToggleClock(object s, System.Windows.Input.MouseButtonEventArgs e) => _vm.ToggleClock();

    private void ToggleControlBar()
    {
        if (_barHidden) ShowControlBar(); else HideControlBar(byKey: true);
    }

    private void HideControlBar(bool byKey)
    {
        _barHidden = true; _hiddenByKey = byKey;
        if (ReadCursor(out var p)) _lastCursor = p;
        BottomBar.Visibility = Visibility.Collapsed;
        if (WindowStyle == WindowStyle.None) Overlay.Cursor = Cursors.None;
        Overlay.Focus(); Keyboard.Focus(Overlay);              // shortcuts must keep working
        _surfaceTimer.Stop(); _surfaceTimer.Start();
    }

    private void ShowControlBar()
    {
        _lastActivity = Environment.TickCount64;
        if (!_barHidden) return;
        _barHidden = _hiddenByKey = false;
        BottomBar.Visibility = Visibility.Visible;
        Overlay.ClearValue(CursorProperty);
        _surfaceTimer.Stop(); _surfaceTimer.Start();
    }
}

/// <summary>Integer values for the Preferences drop-down (XAML tags would otherwise be text).</summary>
public static class HideChoices
{
    public const int Never = 0, Three = 3, Five = 5, Ten = 10, Fifteen = 15, Thirty = 30, Sixty = 60;
}
