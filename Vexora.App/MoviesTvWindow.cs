using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Movies, TV shows and unmatched videos from the Library. Media files are never changed.</summary>
public sealed partial class MoviesTvWindow : Window
{
    private sealed record Entry(ParsedTitle Title, string Text)
    {
        public override string ToString() => Text;
    }

    private readonly TitleRecordStore _store;
    private Dictionary<string, TitleRecord> _records;
    private readonly Action<string> _play;
    private List<LibraryRow> _rows;
    private readonly Func<string, double> _progress;
    private readonly bool _lowEnd;
    private readonly Func<LibraryRow, Task> _favorite;
    private readonly ComboBox _season = new() { Width = 130, Height = 28, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Image _poster = new() { MaxWidth = 110, MaxHeight = 165, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 10, 8) };
    private readonly TextBlock _details = new() { TextWrapping = TextWrapping.Wrap };
    private List<ParsedTitle> _titles = new();
    private readonly ComboBox _view = new() { Width = 130, Height = 28 };
    private readonly ComboBox _series = new() { Width = 220, Height = 28, Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBox _search = new() { Width = 180, Height = 28, Margin = new Thickness(8, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Search" };
    private readonly ListBox _list = new() { Background = System.Windows.Media.Brushes.Transparent };
    private readonly TextBlock _note = new() { Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };

    public MoviesTvWindow(IReadOnlyList<LibraryRow> rows, string dataDirectory, Action<string> play,
        Func<string, double> progress, Func<LibraryRow, Task> favorite, bool lowEnd = false)
    {
        _lowEnd = lowEnd; _data = dataDirectory; _play = play; _progress = progress; _favorite = favorite;
        _rows = rows.Where(r => r.IsVideo && !r.IsMissing).ToList();
        _store = new TitleRecordStore(Path.Combine(dataDirectory, "titles.json"));
        _records = _store.Load();
        Title = "Movies and TV Shows"; Width = 1100; Height = 680; MinWidth = 820; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        _list.SetResourceReference(ForegroundProperty, "Text");

        foreach (var v in new[] { "Movies", "TV Shows", "Unmatched", "Recently watched" }) _view.Items.Add(v);
        _view.SelectedIndex = 0;
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(_view); top.Children.Add(_series); top.Children.Add(_season); top.Children.Add(_search);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button Add(string text, Action click)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 8, 0, 0), MinWidth = 80 };
            b.SetResourceReference(StyleProperty, text == "Play" ? "AccentButton" : "PillButton");
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        Add("Play", () => Play(Selected));
        var next = Add("Next episode", PlayNext);
        Add("Watched / unwatched", ToggleWatched);
        Add("Favorite", ToggleFavorite);
        Add("Edit details", Edit);
        Add("Reset to automatic", () => { if (Selected is { } t) Change(t.Path, r => r.Correction = null); });

        Add("Search online", SearchOnline);
        Add("Refresh metadata", RefreshMetadata);
        Add("Refresh artwork", RefreshArtwork);
        Add("Choose poster", () => ChooseImage(backdrop: false));
        Add("Choose backdrop", () => ChooseImage(backdrop: true));
        var load = Add("Load season info", LoadSeason);
        Add("Clear online match", ClearOnline);

        var bottom = new StackPanel(); bottom.Children.Add(_note); bottom.Children.Add(buttons);
        var root = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(bottom);
        var side = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        // Small poster beside the title and facts, so they are visible without scrolling.
        var facts = new StackPanel();
        facts.Children.Add(_heading); facts.Children.Add(_online);
        var card = new DockPanel();
        DockPanel.SetDock(_poster, Dock.Left); card.Children.Add(_poster); card.Children.Add(facts);
        foreach (var part in new UIElement[] { _backdrop, card, _overview, _episodes, _details }) side.Children.Add(part);
        var scroll = new ScrollViewer { Content = side, Width = 360, Margin = new Thickness(12, 0, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        SizeChanged += (_, e) => scroll.Width = Math.Clamp(e.NewSize.Width * 0.34, 260, 440);
        DockPanel.SetDock(scroll, Dock.Right); root.Children.Add(scroll); root.Children.Add(_list);
        Content = root;

        void TvButtons() => next.Visibility = load.Visibility = _view.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        TvButtons();
        _view.SelectionChanged += (_, _) => { TvButtons(); Show_(); };
        _series.SelectionChanged += (_, _) => { FillSeasons(); Show_(); };
        _season.SelectionChanged += (_, _) => Show_();
        _list.SelectionChanged += (_, _) => ShowSide();
        _search.TextChanged += (_, _) => Show_();
        _list.MouseDoubleClick += (_, _) => Play(Selected);
        Reload();
    }

    private ParsedTitle? Selected => (_list.SelectedItem as Entry)?.Title;
    private SeriesShelf? Series => MediaShelf.Series(_titles).FirstOrDefault(s => s.Name.Equals(_series.SelectedItem as string, StringComparison.OrdinalIgnoreCase));
    private bool Watched(string path) => _records.TryGetValue(path, out var r) && r.Watched;

    private void Reload()
    {
        _byPath = new(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows) _byPath[r.Path] = r;
        var season = _season.SelectedItem as string;
        _titles = _rows.Select(r => MediaShelf.Resolve(r.Path, _records)).ToList();
        var keep = _series.SelectedItem as string;
        var names = MediaShelf.Series(_titles).Select(s => s.Name).ToList();
        _series.ItemsSource = names;
        _series.SelectedItem = names.FirstOrDefault(n => n.Equals(keep, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault();
        FillSeasons();
        if (season is not null && _season.Items.Contains(season)) _season.SelectedItem = season;
        Show_();
    }

    private static string SeasonName(int n) => n == 0 ? "Specials" : $"Season {n}";

    private void FillSeasons()
    {
        var keep = _season.SelectedItem as string;
        var names = new List<string> { "All seasons" };
        if (Series is { } s) names.AddRange(s.Seasons.Select(g => SeasonName(g.Key)));
        _season.ItemsSource = names;
        _season.SelectedItem = keep is not null && names.Contains(keep) ? keep : names[0];
    }

    /// <summary>The Library changed: rebuild, keeping the selection.</summary>
    public void Update(IReadOnlyList<LibraryRow> rows)
    {
        _rows = rows.Where(r => r.IsVideo && !r.IsMissing).ToList();
        Refresh();
    }

    private Dictionary<string, LibraryRow> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private LibraryRow? Row(string path) => _byPath.GetValueOrDefault(path);

    private async void ToggleFavorite()
    {
        if (Selected is { } t && Row(t.Path) is { } row) await _favorite(row);
    }

    private void ShowDetails()
    {
        _poster.Source = null;
        if (Selected is not { } t || Row(t.Path) is not { } row) { _details.Text = ""; return; }
        var lines = new List<string> { t.Title };
        if (t.Year is { } y) lines.Add($"Year: {y}");
        if (t.Kind == TitleKind.Episode) lines.Add($"{SeasonName(t.Season)}, episode {string.Join(", ", t.Episodes ?? [])}");
        if (t.EpisodeTitle.Length > 0) lines.Add(t.EpisodeTitle);
        lines.Add(Watched(t.Path) ? "Watched" : _progress(t.Path) is > 0 and var p ? $"{p:P0} played" : "Not watched");
        if (row.Favorite) lines.Add("★ Favorite");
        if (row.DurationMs is { } ms) lines.Add($"Length: {TimeSpan.FromMilliseconds(ms):h\\:mm\\:ss}");
        lines.Add($"Size: {row.Size / 1048576.0:N0} MB");
        lines.Add(row.FileName);
        _details.Text = string.Join("\n", lines);
        if (PosterFiles.Candidates(t.Path).FirstOrDefault(File.Exists) is not { } file) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 200;
            image.UriSource = new Uri(Path.GetFullPath(file));
            image.EndInit();
            _poster.Source = image;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { }
    }

    private void Show_()
    {
        var tv = _view.SelectedIndex == 1;
        _series.Visibility = tv ? Visibility.Visible : Visibility.Collapsed;
        _season.Visibility = _series.Visibility;
        IEnumerable<ParsedTitle> items = tv ? (Series?.Episodes ?? Enumerable.Empty<ParsedTitle>())
                .Where(e => _season.SelectedIndex <= 0 || SeasonName(e.Season) == (string)_season.SelectedItem)
            : _titles.Where(t => t.Kind == (_view.SelectedIndex == 0 ? TitleKind.Movie : TitleKind.Unmatched))
                .OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase);
        if (_view.SelectedIndex == 3)
            items = _titles.Where(t => Watched(t.Path) && _records[t.Path].WatchedAt is not null)
                .OrderByDescending(t => _records[t.Path].WatchedAt).Take(50);
        var entries = items.Select(t =>
        {
            var file = Path.GetFileName(t.Path);
            var name = t.Kind switch
            {
                TitleKind.Episode => $"S{t.Season:00}E{string.Join("-E", (t.Episodes ?? []).Select(n => n.ToString("00")))}  {t.EpisodeTitle}",
                TitleKind.Movie => t.Year is { } y ? $"{t.Title} ({y})" : t.Title,
                _ => t.Title.Length > 0 ? t.Title : file,
            };
            if (Row(t.Path) is { Favorite: true }) name = "★ " + name;
            if (!Watched(t.Path) && _progress(t.Path) is > 0 and var p) name += $"  ({p:P0})";
            var text = (Watched(t.Path) ? "✓ " : "    ") + name + (t.Kind == TitleKind.Unmatched ? "" : $"   —   {file}");
            return new Entry(t, text);
        }).Where(e => e.Text.Contains(_search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.ItemsSource = entries;
        _note.Text = tv && Series is { } s ? $"Series: {s.Episodes.Count(e => Watched(e.Path))} of {s.Episodes.Count} files watched. Shown: {entries.Count(e => Watched(e.Title.Path))} of {entries.Count}."
            : entries.Count == 0 ? (_rows.Count == 0 ? "No videos in the Library yet. Add a video folder there first." : "Nothing in this view. Check the other views or clear the search.") : $"{entries.Count} videos";
        ShowSide();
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
        if (Selected is { } t) Change(t.Path, r => { r.Watched = !r.Watched; r.WatchedAt = r.Watched ? DateTime.UtcNow : null; });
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
