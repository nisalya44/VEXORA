using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

/// <summary>A list line that updates in place.</summary>
public sealed class ItemRow(string id) : INotifyPropertyChanged
{
    public string Id { get; } = id;
    public string Text { get; private set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Text;
    public void Set(string text) { if (text == Text) return; Text = text; PropertyChanged?.Invoke(this, new(nameof(Text))); }

    public static ListBox NewList(ObservableCollection<ItemRow> rows)
    {
        var block = new FrameworkElementFactory(typeof(TextBlock));
        block.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Text)));
        block.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        block.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 4));
        var list = new ListBox { ItemsSource = rows, ItemTemplate = new DataTemplate { VisualTree = block } };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        return list;
    }

    /// <summary>Adds, moves, removes and rewrites only what changed, so selection and scrolling survive.</summary>
    public static void Sync(ObservableCollection<ItemRow> rows, IReadOnlyList<(string Id, string Text)> wanted)
    {
        var ids = wanted.Select(w => w.Id).ToHashSet();
        for (int i = rows.Count - 1; i >= 0; i--) if (!ids.Contains(rows[i].Id)) rows.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            int at = i;
            while (at < rows.Count && rows[at].Id != wanted[i].Id) at++;
            if (at == rows.Count) rows.Insert(i, new ItemRow(wanted[i].Id));
            else if (at != i) rows.Move(at, i);
            rows[i].Set(wanted[i].Text);
        }
    }

    public static void Button(Panel panel, string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
        b.Click += (_, _) => click(); panel.Children.Add(b);
    }
}

/// <summary>Preview and confirm a reminder; also used to change the lead time of an existing one.</summary>
public sealed class ReminderDialog : Window
{
    private ReminderDialog(ReminderService service, string title, string channel, DateTime start, int lead)
    {
        Title = "Remind me"; Width = 400; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        var panel = new StackPanel { Margin = new Thickness(16) };
        TextBlock Line(string text)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            panel.Children.Add(t); return t;
        }
        Line(title).FontSize = 17;
        Line("Channel: " + channel);
        Line("Starts: " + service.At(start));
        Line("Timezone: " + service.Zone.DisplayName);
        var presets = new[] { 0, 5, 10, 15, 30 };
        var choice = new ComboBox { ItemsSource = presets.Select(ReminderText.Lead).Append("Custom").ToList() };
        var custom = new TextBox { Text = lead.ToString(), MaxLength = 4, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(choice); panel.Children.Add(custom);
        var preview = Line("");
        preview.Margin = new Thickness(0, 10, 0, 0);
        var ok = new Button { Content = "Save reminder", IsDefault = true, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(ok); panel.Children.Add(cancel);
        void Update()
        {
            bool isCustom = choice.SelectedIndex == presets.Length;
            custom.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            int minutes = -1;
            if (!isCustom) minutes = presets[Math.Max(0, choice.SelectedIndex)];
            else if (int.TryParse(custom.Text, out var v) && v is >= 0 and <= ProgrammeBook.MaxLeadMinutes) minutes = v;
            ok.IsEnabled = minutes >= 0;
            Lead = minutes;
            preview.Text = minutes < 0 ? $"Enter 0 to {ProgrammeBook.MaxLeadMinutes} minutes."
                : $"Reminder ({ReminderText.Lead(minutes).ToLowerInvariant()}): {service.At(start.AddMinutes(-minutes))}"
                  + (start.AddMinutes(-minutes) <= DateTime.UtcNow ? "\nThat time has passed, so it will alert straight away." : "")
                  + "\nVEXORA must be running at that time.";
        }
        choice.SelectionChanged += (_, _) => Update();
        custom.TextChanged += (_, _) => Update();
        choice.SelectedIndex = Array.IndexOf(presets, lead) is var i and >= 0 ? i : presets.Length;
        Update();
        ok.Click += (_, _) => DialogResult = true;
        Content = panel;
    }

    private int Lead { get; set; }

    /// <summary>The chosen lead time in minutes, or null when cancelled.</summary>
    public static int? Ask(ReminderService service, string title, string channel, DateTime start, int lead)
    {
        var d = new ReminderDialog(service, title, channel, start, lead);
        if (Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) is { } owner) d.Owner = owner;
        return d.ShowDialog() == true ? d.Lead : null;
    }

    public static async Task CreateAsync(ReminderService service, ProgrammeRef p)
    {
        if (!service.Options.Enabled) { ReminderService.Tell("Programme reminders are turned off. Turn them on in the Notification Center."); return; }
        if (p.StartUtc <= DateTime.UtcNow) { ReminderService.Tell("This programme has already started."); return; }
        if (Ask(service, p.Title, p.ChannelTitle, p.StartUtc, service.Options.DefaultLeadMinutes) is { } lead)
            await service.ChangeAsync(b => b.AddReminder(p, lead, DateTime.UtcNow, service.Options.MaxActive));
    }

    public static async Task EditAsync(ReminderService service, ProgrammeReminder r)
    {
        if (Ask(service, r.ProgrammeTitle, r.ChannelTitle, r.StartUtc, r.LeadMinutes) is { } lead)
            await service.ChangeAsync(b => b.Edit(r.Id, lead, DateTime.UtcNow));
    }
}
