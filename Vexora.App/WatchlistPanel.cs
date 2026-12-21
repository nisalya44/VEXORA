using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

/// <summary>The Watchlist tab of the TV Guide.</summary>
public sealed class WatchlistPanel : DockPanel, IDisposable
{
    private readonly ReminderService _service;
    private readonly ObservableCollection<ItemRow> _rows = new();
    private readonly ListBox _list;
    private readonly TextBox _search = new() { Width = 220, MaxLength = 100 };
    private readonly ComboBox _filter = new() { Width = 170, Margin = new Thickness(8, 0, 0, 0) };
    private readonly ComboBox _sort = new() { Width = 150, Margin = new Thickness(8, 0, 0, 0), ItemsSource = new[] { "Earliest first", "Latest first" }, SelectedIndex = 0 };
    private readonly TextBox _note = new() { MaxLength = ProgrammeBook.MaxNote, Width = 260, Margin = new Thickness(0, 0, 8, 8) };

    public WatchlistPanel(ReminderService service)
    {
        _service = service;
        _list = ItemRow.NewList(_rows);
        _filter.ItemsSource = new[] { "All statuses" }.Concat(Enum.GetValues<ProgrammeState>().Select(s => Words(s))).ToList();
        _filter.SelectedIndex = 0;
        var top = new WrapPanel { Margin = new Thickness(8) };
        top.Children.Add(_search); top.Children.Add(_filter); top.Children.Add(_sort);
        var actions = new WrapPanel { Margin = new Thickness(8, 8, 8, 0) };
        ItemRow.Button(actions, "Details", () => With(w => { service.Actions.OpenProgramme(w); return Task.CompletedTask; }));
        ItemRow.Button(actions, "Watch channel", () => With(w => service.Actions.Watch(w)));
        ItemRow.Button(actions, "Open in IPTV Manager", () => With(w => service.Actions.OpenChannel(w)));
        ItemRow.Button(actions, "Remind me…", () => With(w => ReminderDialog.CreateAsync(service,
            new ProgrammeRef(w.SourceId, w.XmlTvId, w.IptvChannelId, w.ProgrammeTitle, w.ProgrammeSubtitle, w.Episode, w.StartUtc, w.StopUtc, w.ChannelTitle))));
        ItemRow.Button(actions, "Edit reminder…", () => With(async w =>
        {
            if (service.Book.FindReminders(w.SourceId, w.XmlTvId, w.StartUtc).FirstOrDefault(r => r.IsActive) is { } r) await ReminderDialog.EditAsync(service, r);
            else ReminderService.Tell("This programme has no active reminder.");
        }));
        ItemRow.Button(actions, "Use new time", () => With(w => service.ChangeAsync(b => b.AcceptChange(w.Id, DateTime.UtcNow))));
        ItemRow.Button(actions, "Want to watch", () => Mark(WatchStatus.WantToWatch));
        ItemRow.Button(actions, "Watched", () => Mark(WatchStatus.Watched));
        ItemRow.Button(actions, "Not interested", () => Mark(WatchStatus.NotInterested));
        actions.Children.Add(_note);
        ItemRow.Button(actions, "Save note", () => With(w => { var note = _note.Text.Trim(); return service.ChangeAsync(b => b.Watchlist.First(x => x.Id == w.Id).Note = note); }));
        ItemRow.Button(actions, "Remove from Watchlist", () => With(w => service.ChangeAsync(b => b.RemoveWatch(w.Id))));
        ItemRow.Button(actions, "Clear finished…", async () =>
        {
            if (MessageBox.Show("Remove every finished programme from the watchlist?", "Watchlist", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                await service.ChangeAsync(b => b.ClearFinished(DateTime.UtcNow));
        });
        SetDock(top, Dock.Top); Children.Add(top);
        SetDock(actions, Dock.Bottom); Children.Add(actions);
        Children.Add(_list);
        _search.TextChanged += (_, _) => Fill();
        _filter.SelectionChanged += (_, _) => Fill();
        _sort.SelectionChanged += (_, _) => Fill();
        _list.SelectionChanged += (_, _) => _note.Text = Selected?.Note ?? "";
        service.Changed += Fill;
        Fill();
    }

    public void Dispose() => _service.Changed -= Fill;

    private static string Words(Enum value) => System.Text.RegularExpressions.Regex.Replace(value.ToString(), "(?<=[a-z])(?=[A-Z])", " ");
    private WatchlistEntry? Selected => _list.SelectedItem is ItemRow row ? _service.Book.Watchlist.FirstOrDefault(w => w.Id == row.Id) : null;

    /// <summary>Also called by the guide's 30-second clock, so "Airing" and "Finished" stay current.</summary>
    public void Fill()
    {
        var now = DateTime.UtcNow;
        var find = _search.Text.Trim();
        var found = _service.Book.Watchlist
            .Where(w => _filter.SelectedIndex <= 0 || (int)w.State(now) == _filter.SelectedIndex - 1)
            .Where(w => (w.ProgrammeTitle + "\n" + w.ChannelTitle + "\n" + w.Note).Contains(find, StringComparison.CurrentCultureIgnoreCase));
        found = _sort.SelectedIndex == 1 ? found.OrderByDescending(w => w.StartUtc) : found.OrderBy(w => w.StartUtc);
        ItemRow.Sync(_rows, found.Select(w => (w.Id,
            $"{w.ProgrammeTitle}{(string.IsNullOrEmpty(w.ProgrammeSubtitle) ? "" : " · " + w.ProgrammeSubtitle)}  ·  {w.ChannelTitle}\n{_service.At(w.StartUtc)}\n{Words(w.State(now))} · {Words(w.Watch)}"
            + (w.Change == ScheduleChange.Changed && w.NewStartUtc is { } n ? $"\n⚠ Now {_service.At(n)}{(w.NewTitle == null ? "" : " as “" + w.NewTitle + "”")}" : "")
            + (w.Note.Length > 0 ? "\n" + w.Note : ""))).ToList());
    }

    private async void With(Func<WatchlistEntry, Task> action)
    {
        if (Selected is not { } entry) return;
        try { await action(entry); }
        catch (Exception) { ReminderService.Tell("That did not work."); }
    }

    private void Mark(WatchStatus status) => With(w => _service.ChangeAsync(b => b.Watchlist.First(x => x.Id == w.Id).Watch = status));
}
