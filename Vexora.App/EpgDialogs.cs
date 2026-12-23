using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

file static class Ui
{
    public static void Theme(Window w, string title, double width, double height)
    {
        w.Title = title; w.Width = width; w.Height = height; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        w.SetResourceReference(Control.BackgroundProperty, "Bg"); w.SetResourceReference(Control.ForegroundProperty, "Text");
    }
    public static void Button(Panel p, string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
        b.Click += (_, _) => click(); p.Children.Add(b);
    }
}

public sealed class EpgSourcesWindow : Window
{
    private sealed record Item(EpgSource Source, string Label) { public override string ToString() => Label; }
    private readonly EpgStore _store;
    private readonly ListBox _list = new();

    public EpgSourcesWindow(EpgStore store)
    {
        _store = store;
        Ui.Theme(this, "EPG Sources", 760, 480);
        var bar = new WrapPanel { Margin = new Thickness(10) };
        Ui.Button(bar, "Add file…", AddFile);
        Ui.Button(bar, "Add URL…", () => Edit(null, ""));
        Ui.Button(bar, "Edit…", () => With(s => Edit(s, s.Location)));
        Ui.Button(bar, "Enable / disable", () => With(s => Run(() => _store.PutSourceAsync(s.Id, s.Name, s.Location, !s.Enabled, s.RefreshHours))));
        Ui.Button(bar, "Refresh now", () => With(s => Run(() => _store.RefreshAsync(s.Id))));
        Ui.Button(bar, "Refresh all", () => Run(async () => { foreach (var s in _store.Sources.Where(s => s.Enabled)) await _store.RefreshAsync(s.Id); }));
        Ui.Button(bar, "Cancel refresh", () => With(s => _store.Cancel(s.Id)));
        Ui.Button(bar, "Remove", () => With(s =>
        {
            if (MessageBox.Show(this, $"Remove \"{s.Name}\" and its manual mappings?", Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes) Run(() => _store.RemoveSourceAsync(s.Id));
        }));
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar); root.Children.Add(_list);
        Content = root;
        void Changed() => Dispatcher.BeginInvoke(Fill);
        _store.Changed += Changed;
        Closed += (_, _) => _store.Changed -= Changed;
        Loaded += (_, _) => Run(_store.LoadAsync);
    }

    private void Fill()
    {
        var selected = (_list.SelectedItem as Item)?.Source.Id;
        static string When(DateTime? t) => t is { } v ? v.ToLocalTime().ToString("g") : "never";
        _list.ItemsSource = _store.Sources.Select(s => new Item(s,
            $"{s.Name}  [{(s.IsRemote ? "URL" : "File")}, {(s.Enabled ? "enabled" : "disabled")}{(_store.IsRefreshing(s.Id) ? ", refreshing…" : "")}]\n{s.SafeLocation}\n"
            + $"{s.ChannelCount:N0} channels, {s.ProgrammeCount:N0} programmes · last update {When(s.LastSuccessUtc)}"
            + (s.NextRefreshUtc is { } n && s.LastAttemptUtc != null ? $" · next {When(n)}" : "") + $"\n{s.LastResult}")).ToList();
        _list.SelectedItem = _list.Items.Cast<Item>().FirstOrDefault(i => i.Source.Id == selected);
    }

    private void With(Action<EpgSource> action) { if (_list.SelectedItem is Item i) action(i.Source); }

    private async void Run(Func<Task> work)
    {
        try { var task = work(); Fill(); await task; Fill(); }
        catch (Exception ex) { MessageBox.Show(this, ex is InvalidOperationException or IOException or UnauthorizedAccessException ? ex.Message : "That did not work.", Title); }
    }

    private void AddFile()
    {
        var d = new OpenFileDialog { Filter = "XMLTV guide|*.xml;*.gz" };
        if (d.ShowDialog(this) != true) return;
        Run(async () =>
        {
            await _store.PutSourceAsync(null, System.IO.Path.GetFileName(d.FileName), d.FileName, true, 0);
            await _store.RefreshAsync(_store.Sources[^1].Id);
        });
    }

    private void Edit(EpgSource? source, string location)
    {
        bool remote = source == null || source.IsRemote || ProtectedUrl.IsLocked(source.Location);
        var name = new TextBox { Text = source?.Name ?? "My guide", MaxLength = 80 };
        var url = new TextBox { MaxLength = 2000 };
        var hours = new TextBox { Text = (source?.RefreshHours ?? 0).ToString(), MaxLength = 3 };
        var panel = new StackPanel { Margin = new Thickness(16), Width = 380 };
        void Field(string label, UIElement box) { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 2), TextWrapping = TextWrapping.Wrap }); panel.Children.Add(box); }
        Field("Name", name);
        Field(source == null ? "Feed URL (https preferred)" : remote ? "New URL (leave empty to keep the current one)" : "New file path (leave empty to keep)", url);
        if (remote) Field("Refresh every N hours while VEXORA is open (0 = off)", hours);
        var ok = new Button { Content = "Save", IsDefault = true, Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(ok);
        var w = new Window { Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize };
        Ui.Theme(w, source == null ? "Add guide URL" : "Edit guide", double.NaN, double.NaN);
        ok.Click += (_, _) => w.DialogResult = true;
        if (w.ShowDialog() != true) return;
        var target = url.Text.Trim().Length > 0 ? url.Text.Trim() : location;
        Run(async () =>
        {
            if (remote && !ProtectedUrl.IsLocked(target)) XmlTvImporter.Validate(target);
            int.TryParse(hours.Text, out var h);
            await _store.PutSourceAsync(source?.Id, name.Text.Trim().Length > 0 ? name.Text.Trim() : "Guide", target, source?.Enabled ?? true, remote ? h : 0);
        });
    }
}

public sealed class EpgMappingWindow : Window
{
    private sealed record Iptv(GuideRow Row, string Label) { public override string ToString() => Label; }
    private sealed record Guide(EpgKey Key, string Label) { public override string ToString() => Label; }
    private readonly EpgContext _epg;
    private readonly ListBox _channels = new(), _guide = new();
    private readonly ComboBox _show = new() { ItemsSource = new[] { "All channels", "Matched", "Unmatched", "Ambiguous", "Manually mapped" }, SelectedIndex = 0 };
    private readonly TextBox _find = new() { MaxLength = 100 };
    private readonly TextBlock _summary = new() { Margin = new Thickness(10) };
    private List<Guide> _all = new(), _unused = new();
    private GuideSnapshot? _data;
    private string? _select;

    public EpgMappingWindow(EpgContext epg, string? channelId)
    {
        _epg = epg; _select = channelId;
        Ui.Theme(this, "Channel Mapping", 860, 560);
        var bar = new WrapPanel { Margin = new Thickness(10) };
        Ui.Button(bar, "Link selected", () => Save(true));
        Ui.Button(bar, "Remove manual mapping", () => Save(false));
        var unused = new CheckBox { Content = "Only unused guide channels", VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(unused);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition());
        void Column(int column, UIElement header, ListBox list)
        {
            var d = new DockPanel { Margin = new Thickness(6) };
            DockPanel.SetDock(header, Dock.Top); d.Children.Add(header); d.Children.Add(list);
            Grid.SetColumn(d, column); grid.Children.Add(d);
        }
        Column(0, _show, _channels); Column(1, _find, _guide);
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top); root.Children.Add(bar);
        DockPanel.SetDock(_summary, Dock.Bottom); root.Children.Add(_summary); root.Children.Add(grid);
        Content = root;
        void Find() => _guide.ItemsSource = (unused.IsChecked == true ? _unused : _all)
            .Where(g => g.Label.Contains(_find.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        _find.TextChanged += (_, _) => Find();
        unused.Click += (_, _) => Find();
        _show.SelectionChanged += (_, _) => Fill();
        Loaded += async (_, _) => { await Load(); Find(); };
    }

    private async Task Load()
    {
        try
        {
            _data = await _epg.GetAsync();
            var names = _epg.Store.Sources.ToDictionary(s => s.Id, s => s.Name);
            _all = _data.Guides.SelectMany(g => g.Data.Channels.Select(c => new Guide(new(g.SourceId, c.Id),
                $"{c.Names.FirstOrDefault()?.Value ?? c.Id}  ({c.Id}) · {names.GetValueOrDefault(g.SourceId)}"))).ToList();
            var used = _data.Rows.Where(r => r.Key != null).Select(r => r.Key!.Value).ToHashSet();
            _unused = _all.Where(g => !used.Contains(g.Key)).ToList();
            var r = _data.Rows;
            _summary.Text = $"Matched {r.Count(x => x.Key != null):N0} · unmatched {r.Count(x => x.Kind == EpgMatchKind.None):N0} · ambiguous {r.Count(x => x.Kind == EpgMatchKind.Ambiguous):N0}"
                + $" · manual {r.Count(x => x.Kind == EpgMatchKind.Manual):N0} · unused guide channels {_unused.Count:N0}";
            Fill();
        }
        catch (Exception) { _summary.Text = "The guide could not be loaded."; }
    }

    private void Fill()
    {
        if (_data == null) return;
        _select ??= (_channels.SelectedItem as Iptv)?.Row.Channel.Id;
        _channels.ItemsSource = _data.Rows.Where(r => _show.SelectedIndex switch
        {
            1 => r.Key != null, 2 => r.Kind == EpgMatchKind.None, 3 => r.Kind == EpgMatchKind.Ambiguous, 4 => r.Kind == EpgMatchKind.Manual, _ => true,
        }).Select(r => new Iptv(r, $"{r.Channel.DisplayTitle}  —  {(r.Key is { } k ? r.Kind + ": " + k.XmlTvId : r.Kind.ToString())}")).ToList();
        _channels.SelectedItem = _channels.Items.Cast<Iptv>().FirstOrDefault(i => i.Row.Channel.Id == _select);
        if (_channels.SelectedItem != null) _channels.ScrollIntoView(_channels.SelectedItem);
        _select = null;
    }

    private async void Save(bool link)
    {
        if (_channels.SelectedItem is not Iptv c || (link && _guide.SelectedItem is not Guide)) return;
        try
        {
            await _epg.Store.SetMappingAsync(c.Row.Channel.Id, link ? ((Guide)_guide.SelectedItem!).Key : null);
            _select = c.Row.Channel.Id; _epg.Invalidate(); await Load();
        }
        catch (Exception) { _summary.Text = "The mapping could not be saved."; }
    }
}
