using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Vexora.Core;
namespace Vexora.App;

/// <summary>A Now &amp; Next line that updates in place.</summary>
public sealed class NowRow(GuideRow row) : INotifyPropertyChanged
{
    public GuideRow Row { get; } = row;
    public string Text { get; private set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(string text) { if (text == Text) return; Text = text; PropertyChanged?.Invoke(this, new(nameof(Text))); }
}

public sealed record Choice(string Label, IptvScope Scope = IptvScope.All, string? Key = null) { public override string ToString() => Label; }
public sealed record Hit(string Label, GuideRow Row, EpgProgramme Programme) { public override string ToString() => Label; }

public sealed class EpgGuideWindow : Window
{
    private readonly EpgContext _epg;
    private readonly MainViewModel _main;
    private readonly EpgGrid _grid = new() { Focusable = true };
    private readonly ScrollBar _scroll = new() { Orientation = Orientation.Vertical, SmallChange = 1 };
    private readonly ComboBox _filter = new() { Width = 200 }, _zone = new() { Width = 240, DisplayMemberPath = "DisplayName" };
    private readonly ListBox _nowList = new(), _results = new();
    private readonly TextBox _search = new() { Width = 320, MaxLength = 100 };
    private readonly ComboBox _when = new() { Width = 180, Margin = new Thickness(8, 0, 0, 0), ItemsSource = new[] { "Current and upcoming", "Current only", "Upcoming only" }, SelectedIndex = 0 };
    private readonly StackPanel _details = new() { Margin = new Thickness(14) };
    private readonly TextBlock _status = new() { Margin = new Thickness(12, 6, 12, 6) };
    private readonly TabControl _tabs = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private GuideSnapshot? _data;
    private List<GuideRow> _shown = new();
    private CancellationTokenSource? _searching;
    private bool _loading;
    private EpgSourcesWindow? _sources;
    private readonly ReminderService? _reminders;
    private readonly WatchlistPanel? _watchlist;
    private (GuideRow Row, EpgProgramme? Programme)? _shownDetails;
    private ScheduledItem? _pending;

    public EpgGuideWindow(EpgContext epg, MainViewModel main)
    {
        _epg = epg; _main = main;
        Title = "TV Guide"; Width = 1200; Height = 720; MinWidth = 860; MinHeight = 480; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");

        var bar = new WrapPanel { Margin = new Thickness(10, 8, 10, 8) };
        bar.Children.Add(_filter);
        Add(bar, "◀ Earlier", () => Move(_grid.From.AddHours(-EpgGrid.Hours)));
        Add(bar, "Today", Today);
        Add(bar, "Now", JumpNow);
        Add(bar, "Later ▶", () => Move(_grid.From.AddHours(EpgGrid.Hours)));
        _zone.Margin = new Thickness(8, 0, 0, 0); bar.Children.Add(_zone);
        Add(bar, "Sources…", ShowSources);
        Add(bar, "Mapping…", () => ShowMapping(null));
        _reminders = epg.Reminders;
        if (_reminders != null) Add(bar, "Reminders…", _reminders.Actions.ShowCenter);
        if (epg.Recordings is { } rec)
        {
            Add(bar, "Scheduled Recordings…", () => rec.ShowList(this));
            void Refresh() { if (_shownDetails is { } d && _details.Children.Count > 0) Show(d.Row, d.Programme); }
            rec.Scheduler.Changed += Refresh;
            Closed += (_, _) => rec.Scheduler.Changed -= Refresh;
        }

        var guide = new DockPanel();
        DockPanel.SetDock(_scroll, Dock.Right); guide.Children.Add(_scroll); guide.Children.Add(_grid);
        var search = new DockPanel();
        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8) };
        top.Children.Add(_search); top.Children.Add(_when);
        DockPanel.SetDock(top, Dock.Top); search.Children.Add(top); search.Children.Add(_results);
        var template = new DataTemplate();
        var block = new FrameworkElementFactory(typeof(TextBlock));
        block.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(NowRow.Text)));
        block.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        block.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 4));
        template.VisualTree = block; _nowList.ItemTemplate = template;
        ScrollViewer.SetHorizontalScrollBarVisibility(_nowList, ScrollBarVisibility.Disabled);
        _tabs.Items.Add(new TabItem { Header = "Guide", Content = guide });
        _tabs.Items.Add(new TabItem { Header = "Now & Next", Content = _nowList });
        _tabs.Items.Add(new TabItem { Header = "Search", Content = search });
        if (_reminders != null)
        {
            _watchlist = new WatchlistPanel(_reminders);
            _tabs.Items.Add(new TabItem { Header = "Watchlist", Content = _watchlist });
            _reminders.Changed += RemindersChanged;
        }

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar);
        DockPanel.SetDock(_status, Dock.Bottom); root.Children.Add(_status);
        var side = new ScrollViewer { Width = 280, Content = _details };
        DockPanel.SetDock(side, Dock.Right); root.Children.Add(side); root.Children.Add(_tabs);
        Content = root;

        var zones = new List<TimeZoneInfo> { TimeZoneInfo.CreateCustomTimeZone("vexora-local", TimeZoneInfo.Local.BaseUtcOffset, "Local system timezone", "Local"), TimeZoneInfo.Utc };
        zones.AddRange(TimeZoneInfo.GetSystemTimeZones().Where(z => z.Id != TimeZoneInfo.Utc.Id));
        _zone.ItemsSource = zones;

        _grid.Picked += (row, p, button) => { Show(row, p); if (button == MouseButton.Right) Menu(row).IsOpen = true; };
        _grid.SizeChanged += (_, _) => Scrolling();
        _grid.MouseWheel += (_, e) => _scroll.Value -= Math.Sign(e.Delta) * 3;
        _grid.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down) _scroll.Value += e.Key == Key.Up ? -1 : 1;
            else if (e.Key is Key.Left or Key.Right) Move(_grid.From.AddMinutes(e.Key == Key.Left ? -30 : 30));
            else return;
            e.Handled = true;
        };
        _scroll.ValueChanged += (_, _) => { _grid.First = (int)_scroll.Value; _grid.InvalidateVisual(); };
        _filter.SelectionChanged += (_, _) => { if (!_loading) Filter(); };
        _zone.SelectionChanged += async (_, _) =>
        {
            if (_loading || _zone.SelectedItem is not TimeZoneInfo z) return;
            _grid.Zone = z.Id == "vexora-local" ? TimeZoneInfo.Local : z;
            await Safe(() => _epg.Store.SetTimeZoneAsync(z.Id));
            _details.Children.Clear(); Filter();
        };
        _search.TextChanged += (_, _) => { _typing.Stop(); _typing.Start(); };
        _when.SelectionChanged += (_, _) => Search();
        _typing.Tick += (_, _) => { _typing.Stop(); Search(); };
        _results.SelectionChanged += (_, _) => { if (_results.SelectedItem is Hit h) Show(h.Row, h.Programme); };
        _nowList.SelectionChanged += (_, _) => { if (_nowList.SelectedItem is NowRow n) Show(n.Row, _data?.Schedule.Current(n.Row.Key, DateTime.UtcNow)); };
        _nowList.MouseRightButtonUp += (_, _) => { if (_nowList.SelectedItem is NowRow n) Menu(n.Row).IsOpen = true; };
        _results.MouseRightButtonUp += (_, _) => { if (_results.SelectedItem is Hit h) ProgrammeMenu(h.Row, h.Programme).IsOpen = true; };
        _clock.Tick += (_, _) => { _grid.InvalidateVisual(); UpdateNow(); _watchlist?.Fill(); };
        _epg.Changed += Reload;
        Loaded += async (_, _) => { JumpNow(); _clock.Start(); Reload(); await Safe(() => _epg.Store.RefreshDueAsync(DateTime.UtcNow)); };
        Closed += (_, _) => { _clock.Stop(); _typing.Stop(); _searching?.Cancel(); _epg.Changed -= Reload;
            _watchlist?.Dispose(); if (_reminders != null) _reminders.Changed -= RemindersChanged; };
    }

    private static void Add(Panel panel, string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0) };
        b.Click += (_, _) => click(); panel.Children.Add(b);
    }

    private async Task Safe(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) { _status.Text = ex is InvalidOperationException or IOException or UnauthorizedAccessException ? ex.Message : "That did not work."; }
    }

    private async void Reload() => await Safe(async () =>
    {
        _status.Text = "Loading guide…";
        var data = await _epg.GetAsync();
        _loading = true;
        _data = data; _grid.Schedule = data.Schedule; _grid.Selected = null; _details.Children.Clear();
        var id = _epg.Store.TimeZoneId;
        var zone = _zone.Items.Cast<TimeZoneInfo>().FirstOrDefault(z => z.Id == id) ?? (TimeZoneInfo)_zone.Items[0]!;
        _zone.SelectedItem = zone; _grid.Zone = zone.Id == "vexora-local" ? TimeZoneInfo.Local : zone;
        var old = _filter.SelectedItem as Choice;
        var choices = new List<Choice> { new("All channels"), new("★ Favorites", IptvScope.Favorites) };
        choices.AddRange(data.Playlists.Select(p => new Choice("Playlist: " + p.Name, IptvScope.Playlist, p.Id)));
        choices.AddRange(data.Rows.Select(r => r.Channel.EffectiveGroup).Distinct(StringComparer.OrdinalIgnoreCase).Order()
            .Select(g => new Choice("Group: " + g, IptvScope.Group, g)));
        _filter.ItemsSource = choices;
        _filter.SelectedItem = choices.FirstOrDefault(c => c.Scope == old?.Scope && c.Key == old?.Key) ?? choices[0];
        _loading = false;
        Filter();
        if (_pending is { } item) { _pending = null; ShowSaved(item); }
    });

    private void Filter()
    {
        if (_data == null || _filter.SelectedItem is not Choice c) return;
        var rows = _data.Rows.ToDictionary(r => r.Channel.Id);
        _shown = IptvQuery.Apply(_data.Rows.Select(r => r.Channel), c.Scope, c.Key, null, IptvSort.ChannelNumber).Select(x => rows[x.Id]).ToList();
        _grid.Rows = _shown; Scrolling();
        _nowList.ItemsSource = _shown.Where(r => r.Key != null).Select(r => new NowRow(r)).ToList();
        UpdateNow(); Search();
        _status.Text = _data.Rows.Count == 0 ? "Import an IPTV playlist first."
            : _data.Guides.Count == 0 ? "No guide data yet. Open Sources… to add an XMLTV guide and refresh it."
            : $"{_shown.Count:N0} channel(s), {_shown.Count(r => r.Key != null):N0} with guide · Times shown in {_grid.Zone.DisplayName}";
    }

    private void Scrolling()
    {
        _scroll.ViewportSize = _scroll.LargeChange = _grid.PageSize;
        _scroll.Maximum = Math.Max(0, _shown.Count - _grid.PageSize);
        _grid.First = (int)_scroll.Value; _grid.InvalidateVisual();
    }

    private void Move(DateTime from) { _grid.From = from; _grid.InvalidateVisual(); }
    private void JumpNow() { var n = DateTime.UtcNow.AddMinutes(-30); Move(new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute / 30 * 30, 0, DateTimeKind.Utc)); }
    private void Today()
    {
        var day = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _grid.Zone).Date, DateTimeKind.Unspecified);
        while (_grid.Zone.IsInvalidTime(day)) day = day.AddMinutes(30);     // some zones skip midnight
        Move(TimeZoneInfo.ConvertTimeToUtc(day, _grid.Zone));
    }

    private string At(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, _grid.Zone).ToString("ddd d MMM HH:mm");
    private string TitleOf(EpgProgramme p) => EpgProgramme.Pick(p.Titles, _grid.TextLanguage);

    private void UpdateNow()
    {
        if (_data == null || _nowList.ItemsSource is not List<NowRow> list) return;
        var now = DateTime.UtcNow;
        foreach (var n in list)
        {
            var p = _data.Schedule.Current(n.Row.Key, now);
            var next = _data.Schedule.Next(n.Row.Key, now);
            var text = n.Row.Channel.DisplayTitle + "\n";
            if (p == null) text += _data.Schedule.For(n.Row.Key).Length == 0 ? "Programme information unavailable" : "No programme information available for this time";
            else
            {
                var about = EpgProgramme.Pick(p.Descriptions, _grid.TextLanguage);
                text += $"Now: {TitleOf(p)} ({At(p.StartUtc)} – {(p.StopUtc is { } s ? At(s) : "end unknown")})"
                    + (EpgSchedule.Progress(p, now) is { } pc ? $" {pc:0}%" : "") + (about.Length == 0 ? "" : "\n" + (about.Length > 120 ? about[..120] + "…" : about));
            }
            if (next != null) text += $"\nNext: {TitleOf(next)} at {At(next.StartUtc)}" + (next.StopUtc is { } end ? $" ({(end - next.StartUtc).TotalMinutes:0} min)" : "");
            n.Set(text);
        }
    }

    private async void Search() => await Safe(async () =>
    {
        _searching?.Cancel();
        var mine = _searching = new CancellationTokenSource();
        if (_data is not { } data || _search.Text.Trim().Length < 2) { _results.ItemsSource = null; return; }
        var text = _search.Text; var when = (EpgWhen)_when.SelectedIndex;
        var rows = _shown.Where(r => r.Key != null).ToDictionary(r => r.Channel.Id);
        try
        {
            var found = await Task.Run(() => data.Schedule.Search(rows.Values.Select(r => (r.Channel, r.Key!.Value)), text, when, DateTime.UtcNow, 500, mine.Token), mine.Token);
            if (mine.IsCancellationRequested || data != _data) return;
            _results.ItemsSource = found.Select(h => new Hit($"{At(h.Programme.StartUtc)}  {h.Channel.DisplayTitle}: {TitleOf(h.Programme)}", rows[h.Channel.Id], h.Programme)).ToList();
        }
        catch (OperationCanceledException) { }
    });

    private void Line(string label, string? value, double size = 12)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        _details.Children.Add(new TextBlock { Text = label.Length == 0 ? value : label + ": " + value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
    }

    private void Show(GuideRow row, EpgProgramme? p)
    {
        _shownDetails = (row, p);
        _details.Children.Clear();
        if (p == null) { Line("", row.Channel.DisplayTitle, 17); Line("", "Select a programme to see its details."); }
        else
        {
            var lang = _grid.TextLanguage;
            Line("", TitleOf(p), 17);
            Line("", EpgProgramme.Pick(p.SubTitles, lang), 14);
            Line("Channel", row.Channel.DisplayTitle);
            Line("Starts", At(p.StartUtc));
            Line("Ends", p.StopUtc is { } s ? At(s) : "unknown");
            if (p.StopUtc is { } stop) Line("Duration", $"{(stop - p.StartUtc).TotalMinutes:0} min");
            Line("", EpgProgramme.Pick(p.Descriptions, lang));
            Line("Categories", string.Join(", ", p.Categories.Where(c => c.Lang == null || c.Lang.StartsWith(lang)).DefaultIfEmpty(p.Categories.FirstOrDefault()).Select(c => c?.Value).Distinct()));
            Line("Language", p.Language); Line("Original language", p.OriginalLanguage); Line("Country", p.Country); Line("Date", p.Date);
            Line("Episode", p.Episode); Line("Rating", p.Rating);
            Line("Director", string.Join(", ", p.Directors)); Line("Actors", string.Join(", ", p.Actors));
            Line("", p.Premiere ? "Premiere" : null); Line("", p.New ? "New" : null); Line("", p.PreviouslyShown ? "Previously shown" : null);
        }
        var live = p == null || p == _data?.Schedule.Current(row.Key, DateTime.UtcNow);
        if (live) Add(_details, "▶ Watch channel", () => Watch(row.Channel));
        Add(_details, "Channel details", () => Info(row));
        if (p != null && Ref(row, p) is { } item)
            foreach (var (label, action) in ReminderCommands(item)) Add(_details, label, action);
        if (p != null && Ref(row, p) is { } target)
            foreach (var (label, action) in RecordingCommands(target)) Add(_details, label, action);
    }

    private ProgrammeRef? Ref(GuideRow row, EpgProgramme p) => row.Key is not { } k ? null
        : new(k.SourceId, k.XmlTvId, row.Channel.Id, TitleOf(p), EpgProgramme.Pick(p.SubTitles, _grid.TextLanguage), p.Episode, p.StartUtc, p.StopUtc, row.Channel.DisplayTitle);

    private IEnumerable<(string Label, Action Run)> ReminderCommands(ProgrammeRef p)
    {
        if (_reminders is not { } service) yield break;
        var watch = service.Book.FindWatch(p.SourceId, p.XmlTvId, p.StartUtc);
        if (watch == null) yield return ("Add to Watchlist", async () => await service.ChangeAsync(b => b.AddWatch(p, DateTime.UtcNow)));
        else yield return ("Remove from Watchlist", async () => await service.ChangeAsync(b => b.RemoveWatch(watch.Id)));
        var reminder = service.Book.FindReminders(p.SourceId, p.XmlTvId, p.StartUtc).FirstOrDefault(r => r.IsActive);
        if (reminder != null) yield return ("Edit Reminder", async () => await Safe(() => ReminderDialog.EditAsync(service, reminder)));
        if (p.StartUtc > DateTime.UtcNow) yield return (reminder == null ? "Remind Me" : "Add another reminder", async () => await Safe(() => ReminderDialog.CreateAsync(service, p)));
        if (reminder != null) yield return ("View Reminder", service.Actions.ShowCenter);
    }

    /// <summary>A programme with no end time still offers the action, so the reason it cannot be recorded is explained.</summary>
    private IEnumerable<(string Label, Action Run)> RecordingCommands(ProgrammeRef p)
    {
        if (_epg.Recordings is not { } recordings) yield break;
        if (recordings.Scheduler.Find(p.SourceId, p.XmlTvId, p.StartUtc) is { } planned)
            yield return ("Cancel Recording", async () => await recordings.Scheduler.CancelAsync(planned.Id));
        else if (p.StopUtc == null || p.StopUtc > DateTime.UtcNow)
            yield return ("⏺ Schedule Recording", () => recordings.Schedule(this, p));
    }

    private ContextMenu ProgrammeMenu(GuideRow row, EpgProgramme p)
    {
        var menu = new ContextMenu();
        if (Ref(row, p) is { } item)
            foreach (var (label, action) in ReminderCommands(item).Concat(RecordingCommands(item)))
            {
                var m = new MenuItem { Header = label };
                m.Click += (_, _) => action(); menu.Items.Add(m);
            }
        return menu;
    }

    private void RemindersChanged()
    {
        if (_shownDetails is { } d && _details.Children.Count > 0) Show(d.Row, d.Programme);
    }

    /// <summary>Shows a watchlist or reminder programme in the details panel, waiting for the guide to load if needed.</summary>
    public void ShowSaved(ScheduledItem item)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_data is not { } data) { _pending = item; return; }
        bool OnChannel(GuideRow r) => r.Key is { } k && k.SourceId == item.SourceId && string.Equals(k.XmlTvId, item.XmlTvId, StringComparison.OrdinalIgnoreCase);
        var row = data.Rows.FirstOrDefault(r => r.Channel.Id == item.IptvChannelId && OnChannel(r)) ?? data.Rows.FirstOrDefault(OnChannel);
        var p = row == null ? null : data.Schedule.For(row.Key).FirstOrDefault(x => x.StartUtc == item.StartUtc);
        if (row != null && p != null) { Show(row, p); return; }
        _shownDetails = null;
        _details.Children.Clear();
        Line("", item.ProgrammeTitle, 17);
        Line("Channel", item.ChannelTitle);
        Line("Saved start", At(item.StartUtc));
        Line("", "This programme is not in the current guide at its saved time.");
    }

    private void Watch(IptvChannel c)
    {
        if (MediaSource.IsNetwork(c.Url)) _main.OpenStream(c.Url, c.DisplayTitle); else _main.PlayPath(c.Url);
    }

    private void Info(GuideRow r) => MessageBox.Show(this,
        $"{r.Channel.DisplayTitle}\nGroup: {r.Channel.EffectiveGroup}\nTVG ID: {r.Channel.TvgId ?? "not provided"}\nStream: {r.Channel.SafeUrl}\nGuide match: {r.Kind}", "Channel");

    private ContextMenu Menu(GuideRow r)
    {
        var menu = new ContextMenu();
        void Item(string header, Action click) { var m = new MenuItem { Header = header }; m.Click += (_, _) => click(); menu.Items.Add(m); }
        Item("Watch Channel", () => Watch(r.Channel));
        if (_reminders != null && _data?.Schedule.Current(r.Key, DateTime.UtcNow) is { } now && Ref(r, now) is { } current)
            foreach (var (label, action) in ReminderCommands(current)) Item(label + " (current programme)", action);
        Item("Channel Information", () => Info(r));
        Item("Show Current Programme", () => ShowProgramme(r.Channel.Id, false));
        Item("Show Next Programme", () => ShowProgramme(r.Channel.Id, true));
        Item(r.Channel.IsFavorite ? "Remove Favorite" : "Mark Favorite", async () => await Safe(async () =>
        {
            await _epg.Iptv.UpdateAsync(c => { c.SetFavorite(r.Channel.Id, !r.Channel.IsFavorite); return true; });
            _epg.Invalidate();
        }));
        Item("Map to Guide Channel…", () => ShowMapping(r.Channel.Id));
        return menu;
    }

    public async void ShowProgramme(string channelId, bool next) => await Safe(async () =>
    {
        var data = await _epg.GetAsync();
        if (data.Rows.FirstOrDefault(r => r.Channel.Id == channelId) is not { } row) return;
        var p = next ? data.Schedule.Next(row.Key, DateTime.UtcNow) : data.Schedule.Current(row.Key, DateTime.UtcNow);
        Show(row, p);
        if (p == null) _status.Text = "Programme information unavailable";
    });

    public void ShowSources()
    {
        if (_sources == null)
        {
            _sources = new EpgSourcesWindow(_epg.Store) { Owner = this };
            _sources.Closed += (_, _) => _sources = null;
            _sources.Show();
        }
        _sources.Activate();
    }

    public void ShowMapping(string? channelId) => new EpgMappingWindow(_epg, channelId) { Owner = this }.ShowDialog();
}
