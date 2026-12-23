using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class IptvManagerWindow : Window
{
    private const string Caption = "IPTV Channel Manager";
    private readonly IptvManagerViewModel _vm;
    private readonly MainViewModel _main;
    private readonly PlaylistManager _playlist;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _grid, _busy;

    public IptvManagerWindow(IptvManagerViewModel vm, MainViewModel main, PlaylistManager playlist, EpgContext epg, Func<EpgGuideWindow> guide)
    {
        InitializeComponent();
        DataContext = _vm = vm; _main = main; _playlist = playlist;
        _epg = epg; _guide = guide;
        Channels.SelectionChanged += (_, _) => ShowGuideStatus();
        epg.Changed += ShowGuideStatus;
        Closed += (_, _) => epg.Changed -= ShowGuideStatus;
        _vm.Reloaded += epg.Invalidate;
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _vm.Search = SearchBox.Text; _vm.Filter(); };
        Loaded += async (_, _) => await Run(_vm.ReloadAsync);
        Closed += (_, _) => _searchTimer.Stop();
    }

    public Task ReloadAsync() => Run(_vm.ReloadAsync);

    private readonly EpgContext _epg;
    private readonly Func<EpgGuideWindow> _guide;
    private void OpenGuide(object s, RoutedEventArgs e) => _guide();
    private void OpenReminders(object s, RoutedEventArgs e) => _epg.Reminders?.Actions.ShowCenter();

    public async Task SelectChannelAsync(string channelId)
    {
        await ReloadAsync();
        SearchBox.Text = ""; _searchTimer.Stop(); _vm.Search = "";
        _vm.SelectedNav = _vm.Nav.FirstOrDefault(n => !n.IsHeader && n.Scope == IptvScope.All);
        _vm.Filter();
        if (_vm.Rows.FirstOrDefault(r => r.Channel.Id == channelId) is not { } row) return;
        Channels.SelectedItem = row;
        Channels.ScrollIntoView(row);
    }
    private void CurrentProgramme(object s, RoutedEventArgs e) { if (One is { } r) _guide().ShowProgramme(r.Channel.Id, false); }
    private void NextProgramme(object s, RoutedEventArgs e) { if (One is { } r) _guide().ShowProgramme(r.Channel.Id, true); }
    private void GuideSources(object s, RoutedEventArgs e) => _guide().ShowSources();
    private void GuideMapping(object s, RoutedEventArgs e) => _guide().ShowMapping(One?.Channel.Id);

    private async void ShowGuideStatus() => await Run(async () =>
    {
        if (One is not { } r) { GuideText.Text = ""; return; }
        var data = await _epg.GetAsync();
        if (One?.Channel.Id != r.Channel.Id) return;
        var key = data.Rows.FirstOrDefault(x => x.Channel.Id == r.Channel.Id)?.Key;
        GuideText.Text = key == null ? "No guide mapping" : data.Schedule.For(key).Length == 0 ? "No schedule data" : "Guide available";
    });

    // Exception text can contain a stream address, so only our own messages and file errors are shown.
    private async Task Run(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            var text = ex is InvalidOperationException or IOException or UnauthorizedAccessException ? ex.Message : "That did not work. Nothing else was changed.";
            MessageBox.Show(this, text, Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private List<IptvRow> Picked => Channels.SelectedItems.Cast<IptvRow>().ToList();
    private IptvRow? One => Channels.SelectedItem as IptvRow;
    private bool Confirm(string text) => MessageBox.Show(this, text, Caption, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void SearchChanged(object s, TextChangedEventArgs e) { _searchTimer.Stop(); _searchTimer.Start(); }

    private void ToggleView(object s, RoutedEventArgs e)
    {
        _grid = !_grid;
        Channels.ItemTemplate = (DataTemplate)FindResource(_grid ? "GridCard" : "ListRow");
        Channels.ItemsPanel = (ItemsPanelTemplate)FindResource(_grid ? "GridPanel" : "ListPanel");
        ViewBtn.Content = _grid ? "List view" : "Grid view";
    }

    // ------------------------------------------------------------ import, refresh, export
    private async void Import(object s, RoutedEventArgs e)
    {
        if (_busy) return;
        var d = new OpenFileDialog { Filter = "IPTV playlists|*.m3u;*.m3u8", Multiselect = true };
        if (d.ShowDialog(this) != true) return;
        _busy = true;
        foreach (var file in d.FileNames) await Run(() => ImportOne(file));
        _busy = false;
    }

    private async Task ImportOne(string file)
    {
        _vm.Status = "Reading " + Path.GetFileName(file) + "...";
        var parsed = await IptvStore.ReadFileAsync(file);
        var existing = _vm.Playlists.FirstOrDefault(p => string.Equals(p.FilePath, file, StringComparison.OrdinalIgnoreCase));
        var (entries, skipped, duplicates) = await Task.Run(() => IptvCatalog.Prepare(parsed, File.Exists));
        var summary = $"{Path.GetFileName(file)}\n\nChannels recognised: {entries.Count:N0}\nSkipped (unsupported or malformed): {skipped:N0}\nDuplicates: {duplicates:N0}"
            + (parsed.Truncated ? "\nThe list was cut at the 50,000 channel limit." : "");
        string name;
        if (existing != null) { if (!Confirm(summary + "\n\nAlready imported. Refresh it now?")) return; name = existing.Name; }
        else
        {
            if (Ask("Playlist name", summary, Path.GetFileNameWithoutExtension(file)) is not { } n) return;
            name = n.Length > 0 ? n : Path.GetFileNameWithoutExtension(file);
        }
        var r = await _vm.ChangeAsync(c => c.Import(file, name, parsed, File.Exists, DateTime.UtcNow));
        _vm.Status = Describe(r);
    }

    private static string Describe(IptvImportReport r) => $"Added {r.Added:N0}, updated {r.Updated:N0}, removed {r.Removed:N0}, skipped {r.Skipped:N0}, duplicates {r.Duplicates:N0}";

    private IptvPlaylist? CurrentPlaylist()
    {
        var id = _vm.SelectedNav is { Scope: IptvScope.Playlist } n ? n.Key : One?.Channel.PlaylistId;
        var p = _vm.Playlists.FirstOrDefault(x => x.Id == id);
        if (p == null) _vm.Status = "Select a playlist or one of its channels first";
        return p;
    }

    private async void RefreshPlaylist(object s, RoutedEventArgs e)
    {
        if (_busy || CurrentPlaylist() is not { } p) return;
        _busy = true;
        await Run(async () =>
        {
            var parsed = await IptvStore.ReadFileAsync(p.FilePath);
            var r = await _vm.ChangeAsync(c => c.Import(p.FilePath, p.Name, parsed, File.Exists, DateTime.UtcNow));
            MessageBox.Show(this, p.Name + " refreshed.\n" + Describe(r), Caption);
        });
        _busy = false;
    }

    private async void RemovePlaylist(object s, RoutedEventArgs e)
    {
        if (CurrentPlaylist() is not { } p || !Confirm($"Remove \"{p.Name}\" from the catalogue?\n\nIts favorites, names and tags are removed too. The M3U file is not touched.")) return;
        await Run(() => _vm.ChangeAsync(c => c.RemovePlaylist(p.Id)));
    }

    private async void Export(object s, RoutedEventArgs e)
    {
        var rows = Picked.Count > 1 ? Picked : _vm.Rows;
        if (rows.Count == 0) { _vm.Status = "Nothing to export"; return; }
        if (!Confirm($"Export {rows.Count:N0} channel(s)?\n\nThe file will contain the full stream addresses, including any passwords or tokens. Share it carefully.")) return;
        var d = new SaveFileDialog { Filter = "M3U8 playlist|*.m3u8|M3U playlist|*.m3u", FileName = "channels.m3u8" };
        if (d.ShowDialog(this) != true) return;
        await Run(async () =>
        {
            if (_vm.Playlists.Any(p => string.Equals(p.FilePath, d.FileName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("That is an imported source file. Choose another name.");
            var entries = rows.Select(r => r.Channel.ToM3uEntry()).ToList();
            await Task.Run(() => File.WriteAllText(d.FileName, M3u.Write(entries), new UTF8Encoding(false)));
            int locked = entries.Count(x => ProtectedUrl.IsLocked(x.Source));
            _vm.Status = $"Exported {entries.Count - locked:N0} channel(s)" + (locked > 0 ? $", {locked:N0} locked address(es) left out" : "");
        });
    }

    // ------------------------------------------------------------ channel actions
    private void Play(object? s, RoutedEventArgs? e)
    {
        if (One is not { } r) return;
        if (MediaSource.IsNetwork(r.Channel.Url)) _main.OpenStream(r.Channel.Url, r.Title); else _main.PlayPath(r.Channel.Url);
    }

    private static MediaItem Item(IptvRow r) => new(r.Channel.Url, r.Title);

    private void AddToPlaylist(object s, RoutedEventArgs e)
    {
        var rows = Picked;
        var added = rows.Count(r => MediaSource.IsNetwork(r.Channel.Url) ? _playlist.AddStream(r.Channel.Url, r.Title) : _playlist.AddPaths(new[] { r.Channel.Url }) > 0);
        _vm.Status = $"Added {added} of {rows.Count} to the current playlist";
    }

    private void Queue(object s, RoutedEventArgs e) { foreach (var r in Picked) _playlist.Enqueue(Item(r)); _vm.Status = "Added to queue"; }
    private void PlayNext(object s, RoutedEventArgs e) { foreach (var r in Enumerable.Reverse(Picked)) _playlist.QueueNext(Item(r)); _vm.Status = "Plays next"; }

    private async void ToggleFavorite(object s, RoutedEventArgs e)
    {
        var rows = Picked;
        if (rows.Count == 0) return;
        bool value = !rows.All(r => r.Channel.IsFavorite);
        await Run(() => _vm.ChangeAsync(c => { foreach (var r in rows) c.SetFavorite(r.Channel.Id, value); }));
        Reselect(rows[0].Channel.Id);
    }

    private async Task Edit(string label, Func<IptvRow, string> current, Action<IptvCatalog, string, string> apply)
    {
        if (One is not { } r || Ask(label, "Leave empty to use the value from the playlist.", current(r)) is not { } value) return;
        await Run(() => _vm.ChangeAsync(c => apply(c, r.Channel.Id, value)));
        Reselect(r.Channel.Id);
    }

    private void Reselect(string id)
    {
        if (_vm.Rows.FirstOrDefault(r => r.Channel.Id == id) is { } row) { Channels.SelectedItem = row; Channels.ScrollIntoView(row); }
    }

    private async void EditName(object s, RoutedEventArgs e) => await Edit("Display name", r => r.Title, (c, id, v) => c.SetTitle(id, v));
    private async void EditGroup(object s, RoutedEventArgs e) => await Edit("Group", r => r.Group, (c, id, v) => c.SetGroup(id, v));
    private async void EditTags(object s, RoutedEventArgs e) => await Edit("Tags (comma separated)", r => string.Join(", ", r.Channel.Tags), (c, id, v) => c.SetTags(id, v.Split(',')));

    private void CopySafeUrl(object s, RoutedEventArgs e)
    {
        if (Picked.Count == 0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine, Picked.Select(r => r.SafeUrl))); _vm.Status = "Copied (server only, no sign-in details)"; }
        catch (System.Runtime.InteropServices.ExternalException) { _vm.Status = "The clipboard is busy, try again"; }
    }

    private async void RemoveChannels(object? s, RoutedEventArgs? e)
    {
        var rows = Picked;
        if (rows.Count == 0 || !Confirm($"Remove {rows.Count} channel(s) from the catalogue? The source file is not touched.")) return;
        await Run(() => _vm.ChangeAsync(c => { foreach (var r in rows) c.Hide(r.Channel.Id); }));
    }

    private void ListKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Play(null, null); e.Handled = true; }
        else if (e.Key == Key.Delete) { RemoveChannels(null, null); e.Handled = true; }
    }

    private void DoubleClick(object s, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Channels, (DependencyObject)e.OriginalSource) != null) Play(null, null);
    }

    /// <summary>A small text prompt. Null means cancelled; an empty answer is allowed.</summary>
    private string? Ask(string title, string message, string initial)
    {
        var box = new TextBox { Text = initial, MaxLength = 800, Margin = new Thickness(0, 10, 0, 12) };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 8, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(new Button { Content = "Cancel", IsCancel = true, Width = 80 });
        var panel = new StackPanel { Margin = new Thickness(16), Width = 340 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box); panel.Children.Add(row);
        var w = new Window { Title = title, Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
