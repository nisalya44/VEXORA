using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vexora.Core;
namespace Vexora.App;

/// <summary>The time grid. Only the rows on screen are drawn, so large channel lists stay cheap.</summary>
public sealed class EpgGrid : FrameworkElement
{
    private const double Left = 220, Head = 28, Row = 52, OpenWidth = 110;
    public const double Hours = 6;
    private readonly List<(Rect Area, GuideRow Row, EpgProgramme? Programme)> _hits = new();

    public List<GuideRow> Rows { get; set; } = new();
    public EpgSchedule? Schedule { get; set; }
    public DateTime From { get; set; } = DateTime.UtcNow;
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
    public string TextLanguage { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    public int First { get; set; }
    public EpgProgramme? Selected { get; set; }
    public int PageSize => Math.Max(1, (int)((ActualHeight - Head) / Row));
    public event Action<GuideRow, EpgProgramme?, MouseButton>? Picked;

    public EpgGrid() => ClipToBounds = true;

    private Brush Theme(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    private void Label(DrawingContext g, string text, Rect r, Brush brush, double size = 12)
    {
        if (r.Width < 14 || r.Height < 10) return;
        var t = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxTextWidth = r.Width - 8, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
        g.DrawText(t, new Point(r.X + 4, r.Y + (r.Height - t.Height) / 2));
    }

    protected override void OnRender(DrawingContext g)
    {
        _hits.Clear();
        double w = ActualWidth, h = ActualHeight, lane = Math.Max(1, w - Left);
        var now = DateTime.UtcNow;
        var to = From.AddHours(Hours);
        Brush text = Theme("Text"), muted = Theme("Muted"), line = new Pen(Theme("Line"), 1).Brush, accent = Theme("Accent");
        var pen = new Pen(line, 1);
        var dashed = new Pen(muted, 1) { DashStyle = DashStyles.Dash };
        double X(DateTime t) => Left + (t - From).TotalHours / Hours * lane;
        g.DrawRectangle(Theme("Bg"), null, new Rect(0, 0, w, h));
        for (var t = From; t < to; t = t.AddMinutes(30))
        {
            var tick = TimeZoneInfo.ConvertTimeFromUtc(t, Zone);
            Label(g, tick.ToString((tick.Hour == 0 && tick.Minute == 0) ? "ddd HH:mm" : "HH:mm"), new Rect(X(t), 0, lane / 12, Head), muted, 11);
            g.DrawLine(pen, new Point(X(t), Head), new Point(X(t), h));
        }
        for (int i = First, n = 0; i < Rows.Count && Head + n * Row < h; i++, n++)
        {
            var row = Rows[i]; var c = row.Channel; double y = Head + n * Row;
            var name = new Rect(0, y, Left, Row);
            _hits.Add((name, row, null));
            g.DrawRectangle(Theme("Surface"), pen, name);
            g.DrawRoundedRectangle(Theme("AccentDim"), null, new Rect(8, y + 10, 32, 32), 8, 8);
            Label(g, StringInfo.GetNextTextElement(c.DisplayTitle).ToUpperInvariant(), new Rect(14, y + 10, 26, 32), Brushes.White, 14);
            Label(g, $"{c.ChannelNumber} {c.DisplayTitle}{(c.IsFavorite ? " ★" : "")}".Trim(), new Rect(44, y + 6, Left - 46, 22), text, 13);
            Label(g, c.EffectiveGroup, new Rect(44, y + 26, Left - 46, 20), muted, 11);
            g.DrawLine(pen, new Point(Left, y + Row), new Point(w, y + Row));
            bool any = false;
            var list = Schedule?.For(row.Key) ?? Array.Empty<EpgProgramme>();
            var current = Schedule?.Current(row.Key, now);
            foreach (var p in Schedule?.Window(row.Key, From, to) ?? Enumerable.Empty<EpgProgramme>())
            {
                double x1 = Math.Max(Left, X(p.StartUtc)), x2;
                if (p.StopUtc is { } stop) x2 = Math.Min(w, X(stop));
                else
                {
                    var next = list.FirstOrDefault(q => q.StartUtc > p.StartUtc);
                    x2 = Math.Min(w, Math.Min(x1 + OpenWidth, next == null ? w : X(next.StartUtc)));
                }
                if (x2 - x1 < 2) continue;
                any = true;
                var box = new Rect(x1 + 1, y + 3, Math.Max(1, x2 - x1 - 2), Row - 6);
                g.DrawRoundedRectangle(p == current ? Theme("AccentDim") : Theme("Surface"),
                    p == Selected ? new Pen(accent, 2) : p.StopUtc == null ? dashed : pen, box, 5, 5);
                var fg = p == current ? Brushes.White : text;
                Label(g, EpgProgramme.Pick(p.Titles, TextLanguage), new Rect(box.X, box.Y + 2, box.Width, 22), fg);
                Label(g, TimeZoneInfo.ConvertTimeFromUtc(p.StartUtc, Zone).ToString("HH:mm") + (p.StopUtc == null ? " · end unknown" : ""),
                    new Rect(box.X, box.Y + 23, box.Width, 18), fg, 10);
                _hits.Add((box, row, p));
            }
            if (!any) Label(g, row.Key == null ? "No guide mapping" : list.Length == 0 ? "No schedule data" : "No programme information available for this time",
                new Rect(Left + 4, y, lane - 8, Row), muted, 11);
        }
        if (now >= From && now < to) g.DrawLine(new Pen(Brushes.OrangeRed, 2), new Point(X(now), 0), new Point(X(now), h));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        var hit = _hits.LastOrDefault(x => x.Area.Contains(at));
        if (hit.Row == null) return;
        Focus(); Selected = hit.Programme; InvalidateVisual();
        Picked?.Invoke(hit.Row, hit.Programme, e.ChangedButton);
        e.Handled = true;
    }
}
