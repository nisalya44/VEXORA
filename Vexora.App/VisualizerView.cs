using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Draws the spectrum at about 30 fps. Hooked to the render loop only while it has something to animate.</summary>
public sealed class VisualizerView : FrameworkElement
{
    private readonly float[] _window = new float[SpectrumAnalyzer.Size];
    private readonly SpectrumAnalyzer _spectrum = new(VlcAudioTap.SampleRate);
    private readonly Stopwatch _clock = new();
    private VlcAudioTap? _tap;
    private VisualizerStyle _style;
    private long _delayUs;
    private bool _running, _paused;
    private string? _path;

    /// <summary>Low-end PC mode: about 15 fps and lighter ribbons.</summary>
    public bool LowPower { get; set; }

    public void Start(VlcAudioTap tap, VisualizerStyle style, long audioDelayMs, bool paused)
    {
        _tap = tap; _delayUs = audioDelayMs * 1000; _paused = paused;
        if (_path != tap.Path) { _path = tap.Path; _spectrum.Reset(); Array.Clear(_window); InvalidateVisual(); }
        if (_style != style) { _style = style; InvalidateVisual(); }
        if (paused) Unhook();                               // the last frame stays on screen
        else if (!_running) { _running = true; _clock.Restart(); CompositionTarget.Rendering += OnFrame; }
    }

    public void Stop()
    {
        Unhook();
        _tap = null; _path = null;
        _spectrum.Reset(); Array.Clear(_window);
    }

    private void Unhook()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        double dt = _clock.Elapsed.TotalSeconds;
        if (dt < (LowPower ? 0.064 : 0.031) || _tap == null || _paused || !IsVisible) return;
        _clock.Restart();
        if (!_tap.Samples.Read(_tap.Clock - _delayUs, _window)) Array.Clear(_window);   // no data: the bars fall, nothing is invented
        float step = (float)Math.Min(dt, 0.1);
        _spectrum.Process(_window, step);
        _flow += step * (_spectrum.Bass + _spectrum.Mid + _spectrum.Treble) * 1.6f;
        InvalidateVisual();
    }

    private bool _neon;
    private VisualizerPalette _palette;
    private float _flow;        // advances only with real audio energy, so the ribbons rest in silence

    public void SetLook(bool neon, VisualizerPalette palette)
    {
        if (_neon == neon && _palette == palette) return;
        _neon = neon; _palette = palette;
        InvalidateVisual();                                  // also repaints a paused frame
    }

    private Color Theme(string key, Color fallback) => TryFindResource(key) is SolidColorBrush b ? b.Color : fallback;

    private Color[] PaletteColors()
    {
        var stops = VisualizerColors.Stops(_palette);
        if (stops.Length > 0) return stops.Select(x => (Color)ColorConverter.ConvertFromString(x)).ToArray();
        var accent = Theme("Accent", Colors.MediumPurple);
        var warm = Color.FromRgb(255, 92, 168);
        return new[] { accent, Theme("AccentHi", Colors.Violet), warm };
    }

    /// <summary>Colour at position t (0..1) along the palette.</summary>
    private static Color At(Color[] c, double t)
    {
        double x = Math.Clamp(t, 0, 1) * (c.Length - 1);
        int i = Math.Min((int)x, c.Length - 2);
        double f = x - i;
        return Color.FromRgb((byte)(c[i].R + (c[i + 1].R - c[i].R) * f), (byte)(c[i].G + (c[i + 1].G - c[i].G) * f), (byte)(c[i].B + (c[i + 1].B - c[i].B) * f));
    }

    private static SolidColorBrush Solid(Color c, double opacity = 1)
    {
        var b = new SolidColorBrush(c) { Opacity = Math.Clamp(opacity, 0, 1) };
        b.Freeze();
        return b;
    }

    private static Pen Line(Brush brush, double thickness)
    {
        var p = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;
        // Glow needs a dark backdrop, also with the light theme.
        if (_neon || _style == VisualizerStyle.Waveform)
            dc.DrawRoundedRectangle(Solid(Color.FromRgb(5, 6, 12)), null, new Rect(0, 0, w, h), 12, 12);
        var colors = PaletteColors();
        if (_style == VisualizerStyle.Bars) { if (_neon) DrawNeonBars(dc, w, h, colors); else DrawBars(dc, w, h, colors); }
        else if (_style == VisualizerStyle.Circular) DrawCircle(dc, w, h, colors);
        else DrawRibbons(dc, w, h, colors);
    }

    private void DrawBars(DrawingContext dc, double w, double h, Color[] colors)
    {
        var cap = Solid(Theme("Text", Colors.White));
        int n = _spectrum.Bands.Length;
        double slot = w / n, width = Math.Max(1, slot * 0.66);
        for (int i = 0; i < n; i++)
        {
            var color = At(colors, i / (double)(n - 1));
            double x = i * slot + (slot - width) / 2, height = Math.Max(2, _spectrum.Bands[i] * (h - 8));
            dc.DrawRoundedRectangle(Solid(color, 0.16 + 0.18 * _spectrum.Beat), null, new Rect(x - 3, h - height - 3, width + 6, height + 3), 5, 5);
            dc.DrawRoundedRectangle(Solid(color), null, new Rect(x, h - height, width, height), 3, 3);
            dc.DrawRectangle(cap, null, new Rect(x, h - Math.Max(2, _spectrum.Peaks[i] * (h - 8)) - 5, width, 2));
        }
    }

    /// <summary>LED blocks with a halo, mirrored into a fading floor reflection.</summary>
    private void DrawNeonBars(DrawingContext dc, double w, double h, Color[] colors)
    {
        int n = _spectrum.Bands.Length;
        double slot = w / n, width = Math.Max(2, slot * 0.68), floor = h * 0.8;
        const double block = 6, gap = 3;
        int rows = Math.Max(1, (int)((floor - 16) / (block + gap)));
        for (int i = 0; i < n; i++)
        {
            var color = At(colors, i / (double)(n - 1));
            var lit = Solid(color);
            double x = i * slot + (slot - width) / 2;
            int on = Math.Max(1, (int)Math.Round(_spectrum.Bands[i] * rows));
            double height = on * (block + gap);
            dc.DrawRoundedRectangle(Solid(color, 0.10 + 0.14 * _spectrum.Beat), null, new Rect(x - 4, floor - height - 4, width + 8, height + 8), 7, 7);
            for (int r = 0; r < on; r++)
            {
                dc.DrawRoundedRectangle(lit, null, new Rect(x, floor - (r + 1) * (block + gap) + gap, width, block), 2, 2);
                double y = floor + 6 + r * (block + gap);
                if (y + block < h) dc.DrawRoundedRectangle(Solid(color, 0.28 * (1 - (y - floor) / (h - floor))), null, new Rect(x, y, width, block), 2, 2);
            }
            double peakY = floor - Math.Round(_spectrum.Peaks[i] * rows) * (block + gap) - block;
            dc.DrawRectangle(Solid(Colors.White, 0.85), null, new Rect(x, Math.Max(0, peakY), width, 2));
        }
    }

    private void DrawCircle(DrawingContext dc, double w, double h, Color[] colors)
    {
        var center = new Point(w / 2, h / 2);
        double size = Math.Min(w, h) / 2, inner = size * (0.46 + 0.04 * _spectrum.Beat), reach = size * 0.96 - inner;
        int n = _spectrum.Bands.Length;
        double thick = Math.Max(2, Math.PI * inner / n * 0.55);
        for (int i = 0; i < n * 2; i++)                      // mirrored: bass at the top, treble at the bottom
        {
            int b = i < n ? i : n * 2 - 1 - i;
            double a = -Math.PI / 2 + (i + 0.5) * Math.PI / n;
            var dir = new Vector(Math.Cos(a), Math.Sin(a));
            var color = At(colors, b / (double)(n - 1));
            Point from = center + dir * (inner + 8), to = center + dir * (inner + 8 + Math.Max(2, _spectrum.Bands[b] * (reach - 8)));
            dc.DrawLine(Line(Solid(color, _neon ? 0.16 : 0.2), thick * (_neon ? 3 : 2)), from, to);
            if (_neon) dc.DrawLine(Line(Solid(color, 0.35), thick * 1.8), from, to);
            dc.DrawLine(Line(Solid(color), thick), from, to);
            if (!_neon) dc.DrawEllipse(Solid(Theme("Text", Colors.White)), null, center + dir * (inner + _spectrum.Peaks[b] * (reach - 8) + 13), 1.4, 1.4);
        }
        if (!_neon)
        {
            dc.DrawEllipse(null, Line(Solid(colors[0], 0.35 + 0.5 * _spectrum.Beat), 3), center, inner, inner);
            return;
        }
        // Colour ring that runs through the palette and back, with a white-hot inner ring.
        const int arcs = 96;
        for (int i = 0; i < arcs; i++)
        {
            double a0 = i * 2 * Math.PI / arcs, a1 = (i + 1) * 2 * Math.PI / arcs;
            var color = At(colors, 1 - Math.Abs(2.0 * i / arcs - 1));
            Point p0 = center + new Vector(Math.Cos(a0), Math.Sin(a0)) * inner, p1 = center + new Vector(Math.Cos(a1), Math.Sin(a1)) * inner;
            dc.DrawLine(Line(Solid(color), 9), p0, p1);
        }
        double core = inner - 22;
        if (core <= 4) return;
        dc.DrawEllipse(null, Line(Solid(colors[0], 0.08 + 0.12 * _spectrum.Beat), 22), center, core, core);
        dc.DrawEllipse(null, Line(Solid(colors[0], 0.3), 10), center, core, core);
        dc.DrawEllipse(null, Line(Solid(Colors.White, 0.95), 3), center, core, core);
    }

    /// <summary>
    /// Three silk-like ribbons of fine strands. Bass, middle and treble levels set how far each one swells,
    /// the real waveform ripples through it, and it only drifts while there is sound.
    /// </summary>
    private void DrawRibbons(DrawingContext dc, double w, double h, Color[] colors)
    {
        int strands = LowPower ? 7 : 14, points = LowPower ? 70 : 120;
        Span<float> level = stackalloc float[] { _spectrum.Bass, _spectrum.Mid, _spectrum.Treble };
        for (int r = 0; r < 3; r++)
        {
            var stops = new GradientStopCollection();
            for (int k = 0; k <= 6; k++) stops.Add(new GradientStop(At(colors, (k / 6.0 + r * 0.22) % 1.001), k / 6.0));
            var brush = new LinearGradientBrush(stops, new Point(0, 0), new Point(w, 0)) { MappingMode = BrushMappingMode.Absolute };
            brush.Freeze();
            double swell = h * (0.015 + 0.36 * level[r] * level[r] + 0.05 * _spectrum.Beat);
            for (int s = 0; s < strands; s++)
            {
                double spread = s / (double)(strands - 1);
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    for (int i = 0; i < points; i++)
                    {
                        double u = i / (double)(points - 1);
                        double envelope = Math.Pow(Math.Sin(Math.PI * u), 0.7);              // thin at both edges
                        double angle = u * Math.PI * (2.2 + r * 0.9) + _flow * (1 + r * 0.35) + r * 2.1 + spread * 1.5;
                        double ripple = _window[i * (_window.Length - 1) / (points - 1)] * h * 0.07;
                        double y = h / 2 + envelope * (Math.Sin(angle) * swell * (0.45 + 0.55 * spread)
                                   + Math.Sin(angle * 1.9 - _flow * 0.6) * swell * 0.25 + ripple);
                        var p = new Point(u * w, y);
                        if (i == 0) g.BeginFigure(p, false, false); else g.LineTo(p, true, true);
                    }
                }
                geometry.Freeze();
                if (s == strands - 1)                                                        // bright crest with a halo
                {
                    dc.PushOpacity(_neon ? 0.16 : 0.08); dc.DrawGeometry(null, Line(brush, _neon ? 18 : 11), geometry); dc.Pop();
                    dc.PushOpacity(_neon ? 0.35 : 0.2); dc.DrawGeometry(null, Line(brush, 5), geometry); dc.Pop();
                    dc.DrawGeometry(null, Line(brush, 1.4), geometry);
                }
                else
                {
                    dc.PushOpacity(0.12 + 0.35 * spread); dc.DrawGeometry(null, Line(brush, 0.8), geometry); dc.Pop();
                }
            }
        }
    }
}
