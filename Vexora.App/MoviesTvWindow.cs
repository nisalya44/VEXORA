using System.IO;
using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Movies, TV shows and unmatched videos from the Library. Media files are never changed.</summary>
public sealed class MoviesTvWindow : Window
{
    private sealed record Entry(ParsedTitle Title, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly TitleRecordStore _store;
    private Dictionary<string, TitleRecord> _records;
    private readonly Action<string> _play;
    private readonly List<LibraryRow> _rows;
    private List<ParsedTitle> _titles = new();
    private readonly ComboBox _view = new() { Width = 130, Height = 28 };
    private readonly ComboBox _series = new() { Width = 220, Height = 28, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBox _search = new() { Width = 180, Height = 28, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Search" };
    private readonly ListBox _list = new() { Background = System.Windows.Media.Brushes.Transparent };
    private readonly TextBlock _note = new() { Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };

    public MoviesTvWindow(IReadOnlyList<LibraryRow> rows, string dataDirectory, Action<string> play)
    {
        _play = play;
        _rows = rows.Where(r => r.IsVideo && !r.IsMissing).ToList();
        _store = new TitleRecordStore(Path.Combine(dataDirectory, "titles.json"));
        _records = _store.Load();
        Title = "Movies and TV Shows"; Width = 760; Height = 520; MinWidth = 640; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        _list.SetResourceReference(ForegroundProperty, "Text");

        foreach (var v in new[] { "Movies", "TV Shows", "Unmatched" }) _view.Items.Add(v);
        _view.SelectedIndex = 0;
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(_view); top.Children.Add(_series); top.Children.Add(_search);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string text, Action click)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0), MinWidth = 80 };
            b.SetResourceReference(StyleProperty, "PillButton");
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
        }
        Add("Play", () => Play(Selected));
        Add("Next episode", PlayNext);
        Add("Watched / unwatched", ToggleWatched);
        Add("Edit details", Edit);
        Add("Reset to automatic", () => { if (Selected is { } t) Change(t.Path, r => r.Correction = null); });

        var bottom = new StackPanel(); bottom.Children.Add(_note); bottom.Children.Add(buttons);
        var root = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(bottom); root.Children.Add(_list);
        Content = root;

        _view.SelectionChanged += (_, _) => Show_();
        _series.SelectionChanged += (_, _) => Show_();
        _search.TextChanged += (_, _) => Show_();
        _list.MouseDoubleClick += (_, _) => Play(Selected);
        Reload();
    }

    private ParsedTitle? Selected => (_list.SelectedItem as Entry)?.Title;
    private SeriesShelf? Series => MediaShelf.Series(_titles).FirstOrDefault(s => s.Name.Equals(_series.SelectedItem as string, StringComparison.OrdinalIgnoreCase));
    private bool Watched(string path) => _records.TryGetValue(path, out var r) && r.Watched;

    private void Reload()
    {
        _titles = _rows.Select(r => MediaShelf.Resolve(r.Path, _records)).ToList();
        var keep = _series.SelectedItem as string;
        var names = MediaShelf.Series(_titles).Select(s => s.Name).ToList();
        _series.ItemsSource = names;
        _series.SelectedItem = names.FirstOrDefault(n => n.Equals(keep, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
        Show_();
    }

    private void Show_()
    {
        var tv = _view.SelectedIndex == 1;
        _series.Visibility = tv ? Visibility.Visible : Visibility.Collapsed;
        IEnumerable<ParsedTitle> items = tv ? Series?.Episodes ?? Enumerable.Empty<ParsedTitle>()
            : _titles.Where(t => t.Kind == (_view.SelectedIndex == 0 ? TitleKind.Movie : TitleKind.Unmatched))
                .OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase);
        var entries = items.Select(t =>
        {
            var file = Path.GetFileName(t.Path);
            var name = t.Kind switch
            {
                TitleKind.Episode => $"S{t.Season:00}E{string.Join("-E", (t.Episodes ?? []).Select(n => n.ToString("00")))}  {t.EpisodeTitle}",
                TitleKind.Movie => t.Year is { } y ? $"{t.Title} ({y})" : t.Title,
                _ => file,
            };
            var text = (Watched(t.Path) ? "✓ " : "    ") + name + (t.Kind == TitleKind.Unmatched ? "" : $"   —   {file}");
            return new Entry(t, text);
        }).Where(e => e.Text.Contains(_search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.ItemsSource = entries;
        _note.Text = tv && Series is { } s ? $"{s.Episodes.Count(e => Watched(e.Path))} of {s.Episodes.Count} files watched"
            : entries.Count == 0 ? (_rows.Count == 0 ? "No videos in the Library yet. Add a video folder there first." : "Nothing in this view. Check the other views or clear the search.") : $"{entries.Count} videos";
    }

    /// <summary>Picks up watched marks saved while the window is open.</summary>
    public void Refresh()
    {
        var selected = Selected?.Path;
        _records = _store.Load();
        Reload();
        _list.SelectedItem = _list.Items.Cast<Entry>().FirstOrDefault(e => e.Title.Path == selected);
    }

    private void Play(ParsedTitle? t) { if (t is not null) _play(t.Path); }

    private void PlayNext()
    {
        if (_view.SelectedIndex == 1 && Series is { } s && MediaShelf.NextUnwatched(s, _records) is { } next) Play(next);
        else _note.Text = "Choose a TV show with an unwatched episode.";
    }

    private void ToggleWatched()
    {
        if (Selected is { } t) Change(t.Path, r => r.Watched = !r.Watched);
    }

    private void Change(string path, Action<TitleRecord> change)
    {
        _records = _store.Load();
        if (!_records.TryGetValue(path, out var record)) _records[path] = record = new();
        change(record);
        try { _store.Save(_records); Reload(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Reload(); _note.Text = "Could not save: " + e.Message; }
    }

    private void Edit()
    {
        if (Selected is not { } t) return;
        var panel = new StackPanel { Margin = new Thickness(16), Width = 320 };
        var kind = new ComboBox { ItemsSource = Enum.GetValues<TitleKind>(), SelectedItem = t.Kind };
        TextBox Field(string label, string value)
        {
            var box = new TextBox { Text = value };
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 2) });
            panel.Children.Add(box);
            return box;
        }
        panel.Children.Add(kind);
        var title = Field("Movie or series title", t.Title);
        var year = Field("Year (movies)", t.Year?.ToString() ?? "");
        var season = Field("Season", t.Season.ToString());
        var episode = Field("Episode (use commas for several)", string.Join(",", t.Episodes ?? []));
        var name = Field("Episode title", t.EpisodeTitle);
        var error = new TextBlock { Margin = new Thickness(0, 8, 0, 8) };
        var save = new Button { Content = "Save", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(error); panel.Children.Add(save); panel.Children.Add(cancel);
        var w = new Window { Title = "Edit details", Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        w.SetResourceReference(BackgroundProperty, "Bg"); w.SetResourceReference(ForegroundProperty, "Text");
        ParsedTitle? result = null;
        save.Click += (_, _) =>
        {
            result = TitleCorrection.Create(t.Path, (TitleKind)kind.SelectedItem, title.Text, year.Text, season.Text, episode.Text, name.Text);
            if (result is null) error.Text = "Check the title and numbers."; else w.DialogResult = true;
        };
        if (w.ShowDialog() == true) Change(t.Path, r => r.Correction = result);
    }
}
