using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

public sealed class NotificationCenterWindow : Window
{
    private static readonly (string Name, Func<ProgrammeReminder, bool> Has)[] Sections =
    {
        ("Upcoming", r => r.Status is ReminderStatus.Scheduled or ReminderStatus.Disabled),
        ("Delivered", r => r.Status == ReminderStatus.Delivered),
        ("Snoozed", r => r.Status == ReminderStatus.Snoozed),
        ("Missed", r => r.Status == ReminderStatus.Missed),
        ("Acknowledged", r => r.Status == ReminderStatus.Acknowledged),
        ("Schedule changes", r => r.Status != ReminderStatus.Cancelled && r.Change != ScheduleChange.None),
        ("Cancelled", r => r.Status == ReminderStatus.Cancelled),
    };

    private readonly ReminderService _service;
    private readonly ObservableCollection<ItemRow> _rows = new();
    private readonly ListBox _list;
    private readonly TabControl _tabs = new();
    private readonly TextBox _search = new() { MaxLength = 100, Width = 260 };
    private readonly TextBlock _empty = new() { Margin = new Thickness(14), TextWrapping = TextWrapping.Wrap };

    public NotificationCenterWindow(ReminderService service)
    {
        _service = service;
        Title = "Reminders & Notifications"; Width = 860; Height = 600; MinWidth = 560; MinHeight = 400; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        _list = ItemRow.NewList(_rows);
        foreach (var s in Sections) _tabs.Items.Add(new TabItem { Header = s.Name });
        _tabs.SelectedIndex = 0;

        var top = new DockPanel { Margin = new Thickness(10, 8, 10, 4) };
        var label = new TextBlock { Text = "Search ", VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Left); top.Children.Add(label);
        DockPanel.SetDock(_search, Dock.Left); top.Children.Add(_search); top.Children.Add(new Border());

        var actions = new WrapPanel { Margin = new Thickness(10, 8, 10, 0) };
        ItemRow.Button(actions, "Open programme", () => With(r => { _service.Actions.OpenProgramme(r); return Task.CompletedTask; }));
        ItemRow.Button(actions, "Watch channel", () => With(r => _service.Actions.Watch(r)));
        ItemRow.Button(actions, "Edit / reschedule…", () => With(r => ReminderDialog.EditAsync(_service, r)));
        ItemRow.Button(actions, "Snooze 5 min", () => Change(r => b => b.Snooze(r.Id, 5, DateTime.UtcNow)));
        ItemRow.Button(actions, "Snooze 10 min", () => Change(r => b => b.Snooze(r.Id, 10, DateTime.UtcNow)));
        ItemRow.Button(actions, "Snooze 15 min", () => Change(r => b => b.Snooze(r.Id, 15, DateTime.UtcNow)));
        ItemRow.Button(actions, "Dismiss / acknowledge", () => Change(r => b => b.Acknowledge(r.Id, DateTime.UtcNow)));
        ItemRow.Button(actions, "Disable", () => Change(r => b => b.Disable(r.Id)));
        ItemRow.Button(actions, "Re-enable", () => Change(r => b => b.Enable(r.Id, DateTime.UtcNow)));
        ItemRow.Button(actions, "Cancel reminder", () => Change(r => b => b.Cancel(r.Id)));
        ItemRow.Button(actions, "Use new time", () => Change(r => b => b.AcceptChange(r.Id, DateTime.UtcNow)));
        ItemRow.Button(actions, "Keep original time", () => Change(r => b => b.KeepOriginal(r.Id, DateTime.UtcNow)));
        ItemRow.Button(actions, "Clear old notifications…", async () =>
        {
            if (MessageBox.Show(this, "Remove all delivered, acknowledged, missed and cancelled reminders?", Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                await _service.ChangeAsync(b => b.ClearOld());
        });

        var root = new DockPanel();
        foreach (var (element, dock) in new (FrameworkElement, Dock)[] { (top, Dock.Top), (_tabs, Dock.Top), (actions, Dock.Bottom) })
        { DockPanel.SetDock(element, dock); root.Children.Add(element); }
        var options = Options();
        DockPanel.SetDock(options, Dock.Bottom); root.Children.Add(options);
        var area = new Grid();
        area.Children.Add(_list); area.Children.Add(_empty);
        root.Children.Add(area);
        Content = root;

        _tabs.SelectionChanged += (_, e) => { if (e.Source == _tabs) Fill(); };
        _search.TextChanged += (_, _) => Fill();
        _service.Changed += Fill;
        Closed += (_, _) => _service.Changed -= Fill;
        Fill();
    }

    private UIElement Options()
    {
        var o = _service.Options;
        void Save() => _service.Settings.Notify("Reminders");
        var panel = new WrapPanel { Margin = new Thickness(10, 4, 10, 8) };
        void Check(string text, bool value, Action<bool> set)
        {
            var c = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 0, 16, 4), VerticalAlignment = VerticalAlignment.Center };
            c.Click += (_, _) => { set(c.IsChecked == true); Save(); };
            panel.Children.Add(c);
        }
        void Number(string text, int value, Action<int> set, Func<int> get)
        {
            panel.Children.Add(new TextBlock { Text = text + " ", VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Text = value.ToString(), Width = 52, MaxLength = 4, Margin = new Thickness(0, 0, 16, 4) };
            box.LostFocus += (_, _) => { if (int.TryParse(box.Text, out var v)) { set(v); Save(); } box.Text = get().ToString(); };
            panel.Children.Add(box);
        }
        Check("Reminders on", o.Enabled, v => o.Enabled = v);
        Check("Pop-up notifications", o.InAppNotifications, v => o.InAppNotifications = v);
        Number("Default lead (min)", o.DefaultLeadMinutes, v => o.DefaultLeadMinutes = v, () => o.DefaultLeadMinutes);
        Number("Missed after (min)", o.MissedGraceMinutes, v => o.MissedGraceMinutes = v, () => o.MissedGraceMinutes);
        Number("Keep old (days, 0 = always)", o.RetentionDays, v => o.RetentionDays = v, () => o.RetentionDays);
        Number("Max active", o.MaxActive, v => o.MaxActive = v, () => o.MaxActive);
        return panel;
    }

    private void Fill()
    {
        var section = Sections[Math.Max(0, _tabs.SelectedIndex)];
        var find = _search.Text.Trim();
        var found = _service.Book.Reminders.Where(section.Has)
            .Where(r => r.ProgrammeTitle.Contains(find, StringComparison.CurrentCultureIgnoreCase) || r.ChannelTitle.Contains(find, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(r => r.StartUtc).Select(r => (r.Id, Describe(r))).ToList();
        ItemRow.Sync(_rows, found);
        _empty.Text = found.Count > 0 ? "" : find.Length > 0 ? "No reminders match your search."
            : $"Nothing under {section.Name}. Choose “Remind Me” on a programme in the TV Guide to add a reminder.";
        _empty.IsHitTestVisible = false;
    }

    private string Describe(ProgrammeReminder r)
    {
        var text = $"{r.ProgrammeTitle}  ·  {r.ChannelTitle}\nBroadcast: {_service.At(r.StartUtc)}\nReminder: {_service.At(r.Status == ReminderStatus.Snoozed ? r.DueUtc() : r.TriggerUtc)} ({ReminderText.Lead(r.LeadMinutes).ToLowerInvariant()})"
            + $"\n{r.Status} · created {_service.At(r.CreatedUtc)}";
        if (r.Change == ScheduleChange.Unavailable) text += "\n⚠ No longer in the guide";
        if (r.Change == ScheduleChange.Changed && r.NewStartUtc is { } n)
            text += $"\n⚠ Schedule changed: now {_service.At(n)}{(r.NewTitle == null ? "" : " as “" + r.NewTitle + "”")}{(r.KeepOriginal ? " (keeping original)" : "")}";
        return text;
    }

    private async void With(Func<ProgrammeReminder, Task> action)
    {
        if (_list.SelectedItem is not ItemRow row || _service.Book.Reminders.FirstOrDefault(r => r.Id == row.Id) is not { } reminder) return;
        try { await action(reminder); }
        catch (Exception) { ReminderService.Tell("That did not work."); }
    }

    private void Change(Func<ProgrammeReminder, Action<ProgrammeBook>> change) => With(r => _service.ChangeAsync(change(r)));
}
