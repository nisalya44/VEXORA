using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.App;

// Phase 7I: floating mini player. The one VideoView moves between this window and MiniPlayerWindow. WPF re-parents the native
// video window when it moves (it is not destroyed), so the same player keeps rendering and nothing is restarted.
public partial class MainWindow
{
    private MiniPlayerWindow? _mini;
    private MiniControls? _miniControls;
    private bool _miniActive, _miniSwitching;
    private readonly MinimizePause _minimizePause = new();
    private readonly DispatcherTimer _miniTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private CursorPoint _miniCursor;
    private long _miniActivity;
    private Point? _miniPress;

    private void StartMiniPlayer()
    {
        _miniTimer.Tick += (_, _) => WatchMini();
        Overlay.MouseMove += MiniDrag;
        Overlay.MouseLeftButtonUp += MiniClickUp;
        Overlay.PreviewKeyDown += (_, _) => { if (_miniActive) ShowMiniControls(); };
    }

    private void ShowMiniPlayer(object s, RoutedEventArgs e) => ToggleMiniPlayer();
    private async void ReturnFromMini(object s, RoutedEventArgs e) => await ExitMiniAsync();

    private async void ToggleMiniPlayer()
    {
        if (_miniActive) await ExitMiniAsync(); else await EnterMiniAsync();
    }

    private async Task EnterMiniAsync()
    {
        if (_miniActive || _miniSwitching) return;
        if (_player.Native.State is not (VLCState.Playing or VLCState.Paused or VLCState.Buffering or VLCState.Opening))
        {
            _vm.Status = "Play something first, then open the mini player";
            return;
        }
        _miniSwitching = true;
        try
        {
            if (WindowStyle == WindowStyle.None) ToggleFullscreen();
            if (_mini == null)
            {
                _mini = new MiniPlayerWindow(_vm, _settings);
                _mini.ReturnRequested += async () => await ExitMiniAsync();
                _mini.StateChanged += (_, _) => ApplyMinimizeRule();
                _mini.KeyDown += Keys;
                _mini.PinChanged += SyncOverlayOrder;
            }
            if (_miniControls == null)
            {
                _miniControls = new MiniControls(_vm);
                _miniControls.ReturnRequested += async () => await ExitMiniAsync();
                _miniControls.FullscreenRequested += async () => await MiniFullscreenAsync();
            }
            _mini.Present();
            _miniActive = true;
            VideoPlaceholder.Visibility = Visibility.Visible;
            if (!await MoveVideoAsync(toMini: true)) throw new InvalidOperationException("the video overlay did not follow");
            Overlay.Children.Add(_miniControls);
            ShowMiniControls();
            _miniTimer.Start();
            SyncOverlayOrder();
            Overlay.Focus();
            UpdateVisualizer();
        }
        catch (Exception ex)
        {
            await RestoreVideoAsync();                       // roll back: playback stays in the main window
            _vm.Status = "Mini player couldn't open: " + Redactor.Clean(ex.Message);
        }
        finally { _miniSwitching = false; }
    }

    private async Task ExitMiniAsync()
    {
        if (!_miniActive || _miniSwitching) return;
        _miniSwitching = true;
        try { await RestoreVideoAsync(); }
        catch (Exception ex) { _vm.Status = "Couldn't return the video: " + Redactor.Clean(ex.Message); }
        finally { _miniSwitching = false; }
    }

    private async Task RestoreVideoAsync()
    {
        _miniTimer.Stop();
        _miniPress = null;
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        if (_miniControls != null) Overlay.Children.Remove(_miniControls);
        Overlay.ClearValue(CursorProperty);
        bool back = await MoveVideoAsync(toMini: false);
        _miniActive = false;
        VideoPlaceholder.Visibility = Visibility.Collapsed;
        _mini?.SaveBounds();
        _mini?.Hide();
        ApplyMinimizeRule();
        Activate();
        SyncOverlayOrder();
        Overlay.Focus();
        UpdateVisualizer();
        _surfaceTimer.Stop(); _surfaceTimer.Start();
        if (!back) _vm.Status = "If the video area stays blank, restart VEXORA";
    }

    /// <summary>
    /// Takes the VideoView out of one window and puts it in the other. The dispatcher yields in between so that WPF raises
    /// Unloaded before Loaded: that is when LibVLCSharp's overlay window lets go of the old owner and takes the new one.
    /// Returns false when the overlay did not end up over the target.
    /// </summary>
    private async Task<bool> MoveVideoAsync(bool toMini)
    {
        _surfaceTimer.Stop();
        Video.ClearValue(WidthProperty);
        Window target = toMini ? _mini! : this;
        if (_mini != null && ReferenceEquals(_mini.Host.Child, Video)) { if (toMini) return true; _mini.Host.Child = null; }
        else if (VideoHome.Children.Contains(Video)) { if (!toMini) return true; VideoHome.Children.Remove(Video); }
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (toMini) _mini!.Host.Child = Video; else VideoHome.Children.Insert(0, Video);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        return Window.GetWindow(Overlay) is { IsVisible: true } overlay && ReferenceEquals(overlay.Owner, target);
    }

    private async Task MiniFullscreenAsync()
    {
        await ExitMiniAsync();
        if (!_miniActive && WindowStyle != WindowStyle.None) ToggleFullscreen();
    }

    /// <summary>Dialogs belong to the main window, so it must be on screen before one opens.</summary>
    private void ShowMainForDialog()
    {
        if (_miniActive && WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
    }

    private void ApplyMinimizeRule()
    {
        var action = _minimizePause.Update(WindowState == WindowState.Minimized, _miniActive,
            _mini?.WindowState == WindowState.Minimized, _player.IsPlaying, _settings.Current.Playback.Engine.PauseWhenMinimized);
        if (action != MinimizeAction.None) _vm.PlayPauseCommand.Execute(null);
    }

    private void CloseMiniForExit()
    {
        _miniTimer.Stop();
        if (_miniActive) _mini?.SaveBounds();
        _mini?.Hide();
    }

    // ---- auto-hiding controls, icons and shape ----
    private void ShowMiniControls()
    {
        _miniActivity = Environment.TickCount64;
        if (_miniControls != null) _miniControls.Visibility = Visibility.Visible;
        Overlay.ClearValue(CursorProperty);
    }

    private void WatchMini()
    {
        if (!_miniActive || _mini == null || _miniControls == null) return;
        _miniControls.Refresh(_player.IsPlaying, _player.Mute);
        uint w = 0, h = 0;
        bool video = AudioStage.Visibility != Visibility.Visible && _player.Native.Size(0, ref w, ref h) && w > 0 && h > 0;
        _mini.SetRatio(video ? w / (double)h : 0);
        if (ReadCursor(out var p))
        {
            bool moved = Math.Abs(p.X - _miniCursor.X) + Math.Abs(p.Y - _miniCursor.Y) > 3;
            _miniCursor = p;
            if (moved && (Overlay.IsMouseOver || _mini.IsMouseOver)) { ShowMiniControls(); return; }
        }
        bool keyboard = _miniControls.IsKeyboardFocusWithin && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        bool busy = _miniControls.IsMouseOver || Mouse.Captured != null || keyboard;
        if (ControlBarRules.ShouldHide(true, false, (Environment.TickCount64 - _miniActivity) / 1000.0, _settings.Current.Playback.MiniPlayerHideSeconds, busy))
        {
            _miniControls.Visibility = Visibility.Hidden;
            Overlay.Cursor = Cursors.None;
        }
    }

    // ---- the video area in the mini player: drag to move, click to pause, double-click for full screen ----
    private async void MiniVideoDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _miniPress = null;
            if (_settings.Current.Playback.ClickToPause && AudioStage.Visibility != Visibility.Visible) _vm.PlayPauseCommand.Execute(null);   // undo the first click
            await MiniFullscreenAsync();
        }
        else _miniPress = e.GetPosition(Overlay);
    }

    private void MiniDrag(object s, MouseEventArgs e)
    {
        if (!_miniActive || _miniPress is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(Overlay);
        if (Math.Abs(now.X - start.X) < 5 && Math.Abs(now.Y - start.Y) < 5) return;
        _miniPress = null;
        try { _mini?.DragMove(); } catch (InvalidOperationException) { /* the button was already released */ }
    }

    private void MiniClickUp(object s, MouseButtonEventArgs e)
    {
        if (!_miniActive || _miniPress == null) return;
        _miniPress = null;
        if (_settings.Current.Playback.ClickToPause && AudioStage.Visibility != Visibility.Visible) _vm.PlayPauseCommand.Execute(null);
    }
}
