using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Vexora.Core;
namespace Vexora.App;

/// <summary>A bookmark as drawn on the timeline.</summary>
public sealed record TimelineMarker(long TimeMs, string Label);

/// <summary>
/// The playback timeline: track, played progress, playhead, bookmark diamonds (top row) and chapter ticks (on the track).
/// Clicking or dragging the track seeks. While dragging only the preview moves; the single native seek happens when the button is
/// released. The diamond row is separate from the track, so markers never interfere with ordinary seeking.
/// Drawn directly (no child controls) so a 15 fps position update stays cheap.
/// </summary>
public sealed class TimelineBar : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double), typeof(TimelineBar),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(nameof(DurationMs), typeof(long), typeof(TimelineBar),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BookmarksProperty = DependencyProperty.Register(nameof(Bookmarks), typeof(IReadOnlyList<TimelineMarker>), typeof(TimelineBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ChaptersProperty = DependencyProperty.Register(nameof(Chapters), typeof(IReadOnlyList<ChapterInfo>), typeof(TimelineBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LoopStartMsProperty = DependencyProperty.Register(nameof(LoopStartMs), typeof(long), typeof(TimelineBar),
        new FrameworkPropertyMetadata(-1L, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LoopEndMsProperty = DependencyProperty.Register(nameof(LoopEndMs), typeof(long), typeof(TimelineBar),
        new FrameworkPropertyMetadata(-1L, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>A-B repeat points; -1 means not set. Drawn only, never clickable, so seeking and bookmarks are unaffected.</summary>
    public long LoopStartMs { get => (long)GetValue(LoopStartMsProperty); set => SetValue(LoopStartMsProperty, value); }
    public long LoopEndMs { get => (long)GetValue(LoopEndMsProperty); set => SetValue(LoopEndMsProperty, value); }

    public static readonly DependencyProperty CanSeekProperty = DependencyProperty.Register(nameof(CanSeek), typeof(bool), typeof(TimelineBar), new PropertyMetadata(true));
    /// <summary>False for a live or non-seekable stream: clicks and drags on the track are ignored.</summary>
    public bool CanSeek { get => (bool)GetValue(CanSeekProperty); set => SetValue(CanSeekProperty, value); }

    /// <summary>Playback position, 0..1.</summary>
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public long DurationMs { get => (long)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }
    public IReadOnlyList<TimelineMarker>? Bookmarks { get => (IReadOnlyList<TimelineMarker>?)GetValue(BookmarksProperty); set => SetValue(BookmarksProperty, value); }
    public IReadOnlyList<ChapterInfo>? Chapters { get => (IReadOnlyList<ChapterInfo>?)GetValue(ChaptersProperty); set => SetValue(ChaptersProperty, value); }

    /// <summary>Raised once, with the target fraction (0..1), when a click or drag is completed.</summary>
    public event Action<double>? SeekRequested;
    /// <summary>Raised when a bookmark diamond is clicked.</summary>
    public event Action<TimelineMarker>? MarkerClicked;

    private const double H = 30, Pad = 8, TrackY = 20, MarkerRowY = 12, MarkerHit = 7;
    private static readonly Brush Gold = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xB8, 0x3D)));
    private static readonly Geometry Diamond = MakeDiamond();

    private bool _drag;
    private double _dragFraction;
    private double _hoverX = -1, _tipX;
    private readonly Image _tipImage = new() { Stretch = Stretch.Uniform };
    private readonly Border _tipFrame = new() { Background = Brushes.Black, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };

    /// <summary>Raised while the time tooltip is up, with the time under the pointer.</summary>
    public event Action<long>? PreviewWanted;
    /// <summary>Raised when the tooltip closes.</summary>
    public event Action? PreviewClosed;

    /// <summary>Puts the picture (or a black box until it arrives) above the time.</summary>
    public void ShowPreview(ImageSource? picture)
    {
        _tipImage.Source = picture;
        _tipFrame.Width = picture?.Width ?? 200;
        _tipFrame.Height = picture?.Height ?? 112;
        _tipFrame.Visibility = Visibility.Visible;
        if (_tip.IsOpen) Place();
    }

    public void HidePreview()
    {
        _tipFrame.Visibility = Visibility.Collapsed;
        if (_tip.IsOpen) Place();
    }
    private readonly Popup _tip = new() { Placement = PlacementMode.Relative, AllowsTransparency = true, StaysOpen = true, IsHitTestVisible = false };
    private readonly Border _tipBox = new() { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(8, 4, 8, 5) };
    private readonly TextBlock _tipTime = new() { FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.SemiBold, FontSize = 13 };
    private readonly TextBlock _tipExtra = new() { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };

    public TimelineBar()
    {
        Height = H;
        SnapsToDevicePixels = true;
        Focusable = false;                                  // keyboard shortcuts stay with the window
        var stack = new StackPanel();
        _tipFrame.Child = _tipImage;
        stack.Children.Add(_tipFrame); stack.Children.Add(_tipTime); stack.Children.Add(_tipExtra);
        _tipBox.Child = stack;
        _tip.Child = _tipBox;
        _tip.PlacementTarget = this;
        Unloaded += (_, _) => _tip.IsOpen = false;
    }

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }
    private static Geometry MakeDiamond()
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, -5), true, true);
            c.LineTo(new Point(5, 0), true, false); c.LineTo(new Point(0, 5), true, false); c.LineTo(new Point(-5, 0), true, false);
        }
        g.Freeze();
        return g;
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
    private static Color ColorOf(Brush b, Color fallback) => b is SolidColorBrush s ? s.Color : fallback;

    protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, H);

    private double TrackLeft => Pad;
    private double TrackWidth => Math.Max(1, ActualWidth - 2 * Pad);
    private double XOf(long ms) => TrackLeft + TrackWidth * Math.Clamp(DurationMs <= 0 ? 0 : ms / (double)DurationMs, 0, 1);
    private double FractionAt(double x) => Math.Clamp((x - TrackLeft) / TrackWidth, 0, 1);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w < 24) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, H));        // makes the whole strip hit-testable
        bool active = _drag || IsMouseOver;
        double th = active ? 7 : 5;
        var track = new Rect(TrackLeft, TrackY - th / 2, TrackWidth, th);
        dc.DrawRoundedRectangle(Res("Hover", Brushes.DimGray), null, track, th / 2, th / 2);

        double f = _drag ? _dragFraction : Math.Clamp(double.IsFinite(Fraction) ? Fraction : 0, 0, 1);
        if (DurationMs <= 0) f = 0;
        double hx = TrackLeft + TrackWidth * f;
        if (hx > TrackLeft + 0.5) dc.DrawRoundedRectangle(Res("Accent", Brushes.OrangeRed), null, new Rect(TrackLeft, track.Top, hx - TrackLeft, th), th / 2, th / 2);

        if (DurationMs > 0)
        {
            // chapters: thin notches through the track
            if (Chapters is { Count: > 1 } chapters)
            {
                var pen = new Pen(new SolidColorBrush(ColorOf(Res("Text", Brushes.White), Colors.White)) { Opacity = 0.7 }, 1.6);
                foreach (var c in chapters)
                {
                    if (c.StartMs <= 0 || c.StartMs >= DurationMs) continue;
                    double x = XOf(c.StartMs);
                    dc.DrawLine(pen, new Point(x, track.Top - 2), new Point(x, track.Bottom + 2));
                }
            }
            // A-B repeat: highlighted range on the track, lettered markers under it
            if (LoopStartMs >= 0)
            {
                if (LoopEndMs > LoopStartMs)
                {
                    var tint = new SolidColorBrush(ColorOf(Gold, Colors.Gold)) { Opacity = 0.55 };
                    dc.DrawRectangle(tint, new Pen(Gold, 1), new Rect(XOf(LoopStartMs), track.Top - 2, Math.Max(1, XOf(LoopEndMs) - XOf(LoopStartMs)), th + 4));
                    DrawLoopMarker(dc, "B", XOf(LoopEndMs), track);
                }
                DrawLoopMarker(dc, "A", XOf(LoopStartMs), track);
            }
            // hover guide
            if (!_drag && IsMouseOver && _hoverX >= TrackLeft && _hoverX <= TrackLeft + TrackWidth)
                dc.DrawLine(new Pen(new SolidColorBrush(ColorOf(Res("Text", Brushes.White), Colors.White)) { Opacity = 0.35 }, 1), new Point(_hoverX, track.Top - 3), new Point(_hoverX, track.Bottom + 3));
            // bookmarks: gold diamonds above the track
            if (Bookmarks is { Count: > 0 } marks)
            {
                var edge = new Pen(Res("Bg", Brushes.Black), 1);
                foreach (var m in marks)
                {
                    if (m.TimeMs < 0 || m.TimeMs > DurationMs) continue;
                    dc.PushTransform(new TranslateTransform(XOf(m.TimeMs), MarkerRowY - 3));
                    dc.DrawGeometry(Gold, edge, Diamond);
                    dc.Pop();
                }
            }
        }

        // playhead
        double r = active ? 7 : 6;
        dc.DrawEllipse(Res("Text", Brushes.White), new Pen(Res("Accent", Brushes.OrangeRed), 2), new Point(hx, TrackY), r, r);
    }

    private void DrawLoopMarker(DrawingContext dc, string letter, double x, Rect track)
    {
        dc.DrawLine(new Pen(Gold, 2), new Point(x, track.Top - 4), new Point(x, H));
        var text = new FormattedText(letter, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 8, Gold, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(letter == "A" ? x - text.Width - 2 : x + 3, H - text.Height + 1));
    }

    // ---- mouse ----
    private List<TimelineMarker> MarkersNear(double x)
    {
        if (Bookmarks is not { Count: > 0 } marks || DurationMs <= 0) return new();
        return marks.Where(m => m.TimeMs >= 0 && m.TimeMs <= DurationMs && Math.Abs(XOf(m.TimeMs) - x) <= MarkerHit)
                    .OrderBy(m => Math.Abs(XOf(m.TimeMs) - x)).ToList();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        _hoverX = p.X;
        if (DurationMs <= 0) { Cursor = Cursors.Arrow; HideTip(); return; }
        if (_drag)
        {
            _dragFraction = FractionAt(p.X);                   // preview only: no native seek while the mouse moves
            ShowTimeTip(p.X, _dragFraction);
            InvalidateVisual();
            return;
        }
        var near = p.Y < MarkerRowY + 5 ? MarkersNear(p.X) : new List<TimelineMarker>();
        Cursor = near.Count > 0 ? Cursors.Hand : Cursors.Arrow;
        if (near.Count > 0) ShowMarkerTip(p.X, near); else ShowTimeTip(p.X, FractionAt(p.X));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (DurationMs <= 0) return;
        var p = e.GetPosition(this);
        if (p.Y < MarkerRowY + 5)
        {
            var near = MarkersNear(p.X);
            if (near.Count > 0) { MarkerClicked?.Invoke(near[0]); e.Handled = true; return; }
        }
        if (!CanSeek) return;
        _drag = true;
        _dragFraction = FractionAt(p.X);
        CaptureMouse();
        ShowTimeTip(p.X, _dragFraction);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_drag) return;
        double f = FractionAt(e.GetPosition(this).X);
        _drag = false;
        ReleaseMouseCapture();
        e.Handled = true;
        SeekRequested?.Invoke(f);                              // the one and only native seek of this click or drag
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag) { _drag = false; HideTip(); InvalidateVisual(); }     // capture was taken away (Alt+Tab, dialog): cancel without seeking
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = -1;
        if (!_drag) { HideTip(); InvalidateVisual(); }
    }

    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); InvalidateVisual(); }

    // ---- hover / drag tooltip ----
    private string ChapterAt(long ms)
    {
        if (Chapters is not { Count: > 1 } ch) return "";
        int i = ChapterRules.IndexAt(ch, ms);
        return i < 0 ? "" : $"Chapter {i + 1}: {ch[i].Name}";
    }

    private void ShowTimeTip(double x, double fraction)
    {
        long ms = (long)(fraction * DurationMs);
        Present(x, TimeFormat.Format(ms) + (DurationMs > 0 ? "  /  " + TimeFormat.Format(DurationMs) : ""), ChapterAt(ms));
        if (CanSeek) PreviewWanted?.Invoke(ms); else HidePreview();
    }

    private void ShowMarkerTip(double x, List<TimelineMarker> near)
    {
        var first = near[0];
        string extra = string.Join("\n", near.Take(3).Select(m => m.Label)) + (near.Count > 3 ? $"\n+{near.Count - 3} more" : "");
        HidePreview();
        Present(x, "Bookmark  " + TimeFormat.Format(first.TimeMs), extra);
    }

    private void Present(double x, string line1, string line2)
    {
        _tipBox.Background = Res("SurfaceHi", Brushes.DimGray);
        _tipBox.BorderBrush = Res("Line", Brushes.Gray);
        _tipTime.Foreground = Res("Text", Brushes.White);
        _tipExtra.Foreground = Res("Muted", Brushes.LightGray);
        _tipTime.Text = line1;
        _tipExtra.Text = line2;
        _tipExtra.Visibility = line2.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _tipX = x;
        Place();
        if (!_tip.IsOpen) _tip.IsOpen = true;
    }

    private void Place()
    {
        _tipBox.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var d = _tipBox.DesiredSize;
        _tip.HorizontalOffset = Math.Clamp(_tipX - d.Width / 2, 0, Math.Max(0, ActualWidth - d.Width));
        _tip.VerticalOffset = -(d.Height + 6);
    }

    private void HideTip()
    {
        if (!_tip.IsOpen) return;
        _tip.IsOpen = false;
        PreviewClosed?.Invoke();
    }
}
