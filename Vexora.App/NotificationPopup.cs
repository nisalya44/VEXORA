using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// The in-app notification: one small window in the corner that queues everything due. It never takes focus when it appears
/// and never touches playback. Native Windows toasts are not used (they need an app identity this build does not have).
/// </summary>
public sealed class NotificationPopup : Window
{
    private readonly ReminderService _service;
    private readonly List<ReminderNotice> _queue = new();
    private readonly StackPanel _body = new() { Margin = new Thickness(16) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private int _index;

    public NotificationPopup(ReminderService service)
    {
        _service = service;
        Title = "VEXORA reminder"; Width = 380; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        SetResourceReference(BackgroundProperty, "Surface"); SetResourceReference(ForegroundProperty, "Text");
        var logo = new System.Windows.Controls.Image { Height = 40, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 6) };
        logo.SetResourceReference(System.Windows.Controls.Image.SourceProperty, "VexoraLogo");
        var root = new StackPanel { Margin = _body.Margin };
        _body.Margin = new Thickness(0);
        root.Children.Add(logo);
        root.Children.Add(_body);
        Content = root;
        SizeChanged += (_, _) => { var a = SystemParameters.WorkArea; Left = a.Right - ActualWidth - 16; Top = a.Bottom - ActualHeight - 16; };
        _clock.Tick += (_, _) => Draw();
        _clock.Start();
        Closed += (_, _) => _clock.Stop();
    }

    public void Enqueue(IEnumerable<ReminderNotice> notices)
    {
        foreach (var n in notices) { _queue.RemoveAll(q => q.Reminder.Id == n.Reminder.Id); _queue.Add(n); }
        Draw();
    }

    private void Text(string text, double size = 13, bool bold = false) => _body.Children.Add(new TextBlock
    { Text = text, FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });

    private static void Button(Panel panel, string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 6, 8, 0) };
        b.Click += (_, _) => click(); panel.Children.Add(b);
    }

    private void Next(ReminderNotice done)
    {
        _queue.Remove(done);
        if (_queue.Count == 0) Close(); else Draw();
    }

    private void Draw()
    {
        if (_queue.Count == 0) return;
        _index = Math.Clamp(_index, 0, _queue.Count - 1);
        _body.Children.Clear();
        var actions = new WrapPanel();
        var missed = _queue.Where(n => n.Kind == NoticeKind.Missed).ToList();
        var notice = _queue[_index];
        var r = notice.Reminder;

        // Missed reminders are one summary, not a stack of stale alerts.
        if (notice.Kind == NoticeKind.Missed)
        {
            Text($"{missed.Count} missed reminder{(missed.Count == 1 ? "" : "s")}", 16, true);
            foreach (var m in missed.Take(6)) Text($"{m.Reminder.ProgrammeTitle} · {m.Reminder.ChannelTitle} · {_service.At(m.Reminder.StartUtc)}");
            if (missed.Count > 6) Text($"…and {missed.Count - 6} more");
            Button(actions, "Open Notification Center", () => { _service.Actions.ShowCenter(); Clear(); });
            Button(actions, "Dismiss", Clear);
            void Clear() { _queue.RemoveAll(n => n.Kind == NoticeKind.Missed); if (_queue.Count == 0) Close(); else Draw(); }
        }
        else
        {
            var now = DateTime.UtcNow;
            Text(r.ProgrammeTitle, 16, true);
            Text(r.ChannelTitle);
            if (notice.Kind == NoticeKind.ScheduleChanged)
            {
                Text("Schedule changed", bold: true);
                Text("Was: " + _service.At(r.StartUtc));
                Text("Now: " + (r.NewStartUtc is { } n ? _service.At(n) : "unknown") + (r.NewTitle == null ? "" : " · " + r.NewTitle));
                Button(actions, "Update reminder", async () => { if (await _service.ChangeAsync(b => b.AcceptChange(r.Id, DateTime.UtcNow))) Next(notice); });
                Button(actions, "Keep original", async () => { if (await _service.ChangeAsync(b => b.KeepOriginal(r.Id, DateTime.UtcNow))) Next(notice); });
                Button(actions, "Cancel reminder", async () => { if (await _service.ChangeAsync(b => b.Cancel(r.Id))) Next(notice); });
            }
            else
            {
                if (notice.Kind == NoticeKind.Unavailable) Text("Warning: this programme is no longer in the guide. The time may be out of date.", bold: true);
                Text("Scheduled: " + _service.At(r.StartUtc));
                Text(ReminderText.Until(r.StartUtc, now), 15, true);
                Text("Reminder: " + ReminderText.Lead(r.LeadMinutes));
                Button(actions, "Watch Channel", async () => { await _service.Actions.Watch(r); Next(notice); });
            }
            Button(actions, "Open Programme", () => _service.Actions.OpenProgramme(r));
            foreach (var minutes in new[] { 5, 10, 15 })
                Button(actions, $"Snooze {minutes} min", async () => { if (await _service.ChangeAsync(b => b.Snooze(r.Id, minutes, DateTime.UtcNow))) Next(notice); });
            Button(actions, "Dismiss", async () =>
            {
                if (notice.Kind == NoticeKind.ScheduleChanged || await _service.ChangeAsync(b => b.Acknowledge(r.Id, DateTime.UtcNow))) Next(notice);
            });
        }
        _body.Children.Add(actions);
        if (_queue.Count > 1)
        {
            var nav = new WrapPanel();
            Button(nav, "◀", () => { _index--; Draw(); });
            Button(nav, "▶", () => { _index++; Draw(); });
            nav.Children.Add(new TextBlock { Text = $"{_index + 1} of {_queue.Count}", VerticalAlignment = VerticalAlignment.Bottom });
            _body.Children.Add(nav);
        }
    }
}
