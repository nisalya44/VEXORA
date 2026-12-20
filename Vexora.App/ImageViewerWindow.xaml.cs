using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// A plain, fast picture viewer for screenshots: fit / fit width / fit height / 1:1, zoom toward the pointer, drag to pan, full screen, previous and next.
/// It is a viewer, not an editor. Pictures are decoded off the UI thread (very large ones are capped), the file is never kept open,
/// and the bitmap is dropped when the window closes. It never touches playback.
/// </summary>
public partial class ImageViewerWindow : Window
{
    private enum Mode { Fit, FitWidth, FitHeight, Custom }

    private readonly IReadOnlyList<ScreenshotRecord> _list;
    private int _index;
    private int _version;                      // identifies the latest load, so a slow decode can't replace a newer picture
    private BitmapSource? _bmp;
    private double _scale = 1;                 // DIPs per image pixel
    private Mode _mode = Mode.Fit;
    private bool _dragging; private Point _dragStart; private double _startX, _startY;
    private bool _full; private WindowState _prevState; private WindowStyle _prevStyle; private ResizeMode _prevResize;

    private const double MinZoom = 0.05, MaxZoom = 8;           // screen pixels per image pixel (5% to 800%)

    public ImageViewerWindow(IReadOnlyList<ScreenshotRecord> list, int index)
    {
        InitializeComponent();
        _list = list;
        _index = Math.Clamp(index, 0, Math.Max(0, list.Count - 1));
        Loaded += async (_, _) => { Stage.Focus(); await ShowAsync(_index); };
        DpiChanged += (_, _) => Reapply();
        Closed += (_, _) => { _version++; Pic.Source = null; _bmp = null; };       // release the decoded image
    }

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

    // ------------------------------------------------------------------ showing a picture
    private async Task ShowAsync(int index)
    {
        if (_list.Count == 0) { Message.Text = "No screenshots to show"; return; }
        _index = (index % _list.Count + _list.Count) % _list.Count;
        var rec = _list[_index];
        int version = ++_version;
        NameText.Text = Path.GetFileName(rec.ImagePath);
        InfoText.Text = $"{_index + 1} / {_list.Count}";
        Title = Path.GetFileName(rec.ImagePath) + " - Screenshot viewer";
        Message.Text = "Loading...";
        var path = rec.ImagePath;
        var img = await Task.Run(() => File.Exists(path) ? ImageInfo.Load(path) : null);
        if (version != _version) return;                                   // the user moved on, or closed the window
        _bmp = img;
        if (img == null)
        {
            Pic.Source = null;
            Message.Text = File.Exists(path) ? "This picture could not be read." : "Image unavailable\nThe file was moved or deleted.";
            InfoText.Text = $"{_index + 1} / {_list.Count}";
            ZoomText.Text = "";
            return;
        }
        Message.Text = "";
        Pic.Width = img.PixelWidth; Pic.Height = img.PixelHeight;          // one image pixel = one unit, so 1:1 is exact whatever the file's DPI says
        Pic.Source = img;
        // Real dimensions come from the decoded file; the catalogue value is only a fallback (a huge picture may have been decoded smaller).
        int w = rec.Width > 0 ? rec.Width : img.PixelWidth, h = rec.Height > 0 ? rec.Height : img.PixelHeight;
        InfoText.Text = $"{w} × {h}   ·   {ScreenshotFormat.FileSize(rec.FileSize)}   ·   {_index + 1} / {_list.Count}";
        _mode = Mode.Fit;
        Reapply();
        if (!SystemParameters.ClientAreaAnimation) return;                  // honours the Windows "animation effects" setting
        Pic.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
    }

    // ------------------------------------------------------------------ zoom maths
    private double ImgW => _bmp?.PixelWidth ?? 1;
    private double ImgH => _bmp?.PixelHeight ?? 1;

    private void Reapply()
    {
        if (_bmp == null) return;
        double sw = Stage.ActualWidth, sh = Stage.ActualHeight;
        if (sw < 2 || sh < 2) return;
        switch (_mode)
        {
            case Mode.Fit: _scale = Math.Min(Math.Min(sw / ImgW, sh / ImgH), 1 / Dpi); Center(); break;   // never enlarged past real size, so nothing is stretched
            case Mode.FitWidth: _scale = Limit(sw / ImgW); Center(); break;
            case Mode.FitHeight: _scale = Limit(sh / ImgH); Center(); break;
            default: _scale = Limit(_scale); ClampMove(); break;
        }
        Apply();
    }

    private double Limit(double dipScale) => Math.Clamp(dipScale, MinZoom / Dpi, MaxZoom / Dpi);

    private void Center()
    {
        Move.X = (Stage.ActualWidth - ImgW * _scale) / 2;
        Move.Y = (Stage.ActualHeight - ImgH * _scale) / 2;
        if (Move.Y < 0 && _mode == Mode.FitWidth) Move.Y = 0;               // a tall picture fitted to the width starts at its top
        if (Move.X < 0 && _mode == Mode.FitHeight) Move.X = 0;
    }

    /// <summary>Keeps the picture from being dragged away: smaller than the window means centred, larger means its edges stay reachable.</summary>
    private void ClampMove()
    {
        double w = ImgW * _scale, h = ImgH * _scale, sw = Stage.ActualWidth, sh = Stage.ActualHeight;
        Move.X = w <= sw ? (sw - w) / 2 : Math.Clamp(Move.X, sw - w, 0);
        Move.Y = h <= sh ? (sh - h) / 2 : Math.Clamp(Move.Y, sh - h, 0);
    }

    private void Apply()
    {
        Scale.ScaleX = Scale.ScaleY = _scale;
        ZoomText.Text = _bmp == null ? "" : $"{Math.Round(_scale * Dpi * 100)}%";
    }

    private void ZoomAt(double factor, Point anchor)
    {
        if (_bmp == null) return;
        double old = _scale, now = Limit(old * factor);
        if (Math.Abs(now - old) < 1e-9) return;
        Move.X = anchor.X - (anchor.X - Move.X) * now / old;               // the point under the pointer stays under the pointer
        Move.Y = anchor.Y - (anchor.Y - Move.Y) * now / old;
        _scale = now; _mode = Mode.Custom;
        ClampMove(); Apply();
    }

    private Point StageCentre => new(Stage.ActualWidth / 2, Stage.ActualHeight / 2);

    private void SetMode(Mode m) { _mode = m; Reapply(); }
    private void ActualSize()
    {
        if (_bmp == null) return;
        var c = StageCentre; double old = _scale, now = 1 / Dpi;
        Move.X = c.X - (c.X - Move.X) * now / old; Move.Y = c.Y - (c.Y - Move.Y) * now / old;
        _scale = now; _mode = Mode.Custom; ClampMove(); Apply();
    }

    // ------------------------------------------------------------------ buttons and keys
    private void PrevClick(object s, RoutedEventArgs e) => _ = ShowAsync(_index - 1);
    private void NextClick(object s, RoutedEventArgs e) => _ = ShowAsync(_index + 1);
    private void FitClick(object s, RoutedEventArgs e) => SetMode(Mode.Fit);
    private void FitWidthClick(object s, RoutedEventArgs e) => SetMode(Mode.FitWidth);
    private void FitHeightClick(object s, RoutedEventArgs e) => SetMode(Mode.FitHeight);
    private void ActualClick(object s, RoutedEventArgs e) => ActualSize();
    private void ZoomInClick(object s, RoutedEventArgs e) => ZoomAt(1.25, StageCentre);
    private void ZoomOutClick(object s, RoutedEventArgs e) => ZoomAt(1 / 1.25, StageCentre);
    private void FullscreenClick(object s, RoutedEventArgs e) => ToggleFullscreen();

    private void OnKeyDown(object s, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: case Key.PageUp: _ = ShowAsync(_index - 1); break;
            case Key.Right: case Key.PageDown: _ = ShowAsync(_index + 1); break;
            case Key.Home: _ = ShowAsync(0); break;
            case Key.End: _ = ShowAsync(_list.Count - 1); break;
            case Key.Add: case Key.OemPlus: ZoomAt(1.25, StageCentre); break;
            case Key.Subtract: case Key.OemMinus: ZoomAt(1 / 1.25, StageCentre); break;
            case Key.D0: case Key.NumPad0: SetMode(Mode.Fit); break;
            case Key.D1: case Key.NumPad1: ActualSize(); break;
            case Key.W: SetMode(Mode.FitWidth); break;
            case Key.H: SetMode(Mode.FitHeight); break;
            case Key.F: case Key.F11: ToggleFullscreen(); break;
            case Key.Escape: if (_full) ToggleFullscreen(); else Close(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void ToggleFullscreen()
    {
        if (!_full)
        {
            _prevState = WindowState; _prevStyle = WindowStyle; _prevResize = ResizeMode;
            WindowState = WindowState.Normal;                              // so the maximise below fills the whole screen
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized;
            Toolbar.Visibility = StatusBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = _prevStyle; ResizeMode = _prevResize; WindowState = _prevState;
            Toolbar.Visibility = StatusBar.Visibility = Visibility.Visible;
        }
        _full = !_full;
        Stage.Focus();
    }

    // ------------------------------------------------------------------ mouse
    private void StageSizeChanged(object s, SizeChangedEventArgs e) => Reapply();

    private void StageWheel(object s, MouseWheelEventArgs e)
    {
        ZoomAt(Math.Pow(1.15, e.Delta / 120.0), e.GetPosition(Stage));
        e.Handled = true;
    }

    private void StageDown(object s, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleFullscreen(); e.Handled = true; return; }
        if (_bmp == null) return;
        _dragging = true; _dragStart = e.GetPosition(Stage); _startX = Move.X; _startY = Move.Y;
        Stage.CaptureMouse(); Stage.Cursor = Cursors.SizeAll;
    }

    private void StageMove(object s, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(Stage);
        Move.X = _startX + (p.X - _dragStart.X); Move.Y = _startY + (p.Y - _dragStart.Y);
        _mode = Mode.Custom; ClampMove();
    }

    private void StageUp(object s, MouseButtonEventArgs e) { if (_dragging) Stage.ReleaseMouseCapture(); }
    private void StageLostCapture(object s, MouseEventArgs e) { _dragging = false; Stage.ClearValue(CursorProperty); }
}
