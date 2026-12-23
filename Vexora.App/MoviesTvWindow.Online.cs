using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>TMDb details and artwork. Nothing here uses the network until a button is pressed.</summary>
public sealed partial class MoviesTvWindow
{
    private string _data = "";
    private bool _busy;
    private readonly TextBlock _heading = new() { TextWrapping = TextWrapping.Wrap, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
    private readonly Image _backdrop = new() { MaxHeight = 160, Margin = new Thickness(0, 0, 0, 8) };
    private readonly TextBlock _online = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBlock _overview = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly StackPanel _episodes = new();

    private string Art => Path.Combine(_data, "tmdb-art");
    private OnlineMatchStore Matches => new(_data);
    private TmdbCache Cache => new(_data);

    /// <summary>The selected title, or in the TV view the first episode of what is shown.</summary>
    private ParsedTitle? Context => Selected ?? (_view.SelectedIndex == 1
        ? Series?.Episodes.FirstOrDefault(e => _season.SelectedIndex <= 0 || SeasonName(e.Season) == (string?)_season.SelectedItem)
        : null);

    private int? SeasonNumber => Selected is { Kind: TitleKind.Episode } t ? t.Season
        : _view.SelectedIndex == 1 && _season.SelectedIndex > 0 ? Context?.Season : null;

    private void ShowSide()
    {
        ShowDetails();
        ShowOnline();
    }

    private void ShowOnline()
    {
        _backdrop.Source = null; _heading.Text = ""; _online.Text = ""; _overview.Text = ""; _episodes.Children.Clear();
        if (Context is not { } t) return;
        _heading.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        _heading.Text = t.Title;
        if (Matches.Find(t) is not { Id: > 0 } m) return;

        _heading.Text = m.Date.Length >= 4 ? $"{m.Title} ({m.Date[..4]})" : m.Title;
        var lines = new List<string>();
        if (m.OriginalTitle.Length > 0 && m.OriginalTitle != m.Title) lines.Add($"Original title: {m.OriginalTitle}");
        lines.Add($"★ TMDb {m.Rating:0.0}/10" + (m.Votes > 0 ? $" ({m.Votes:N0} votes)" : ""));
        if (m.Genres.Length > 0)
        {
            lines.Add(m.Genres);
            if (m.Tv) lines.Add($"{m.Seasons} seasons, {m.Episodes} episodes");
            else if (m.Runtime > 0) lines.Add($"Runtime: {m.Runtime} min");
            if (m.Date.Length > 0) lines.Add(m.Tv ? $"Aired: {m.Date} to {(m.EndDate.Length > 0 ? m.EndDate : "?")}" : $"Released: {m.Date}");
            if (m.Language.Length > 0) lines.Add($"Original language: {m.Language}");
        }
        else if (m.Extra.Length > 0) lines.Add(m.Extra); // saved by an older version
        _online.Text = string.Join("\n", lines);
        _overview.Text = m.Overview;

        var season = m.Tv && SeasonNumber is { } n ? Cache.Season(m.Id, n) : null;
        var seasonPoster = season?.Poster;
        if (seasonPoster is null && m.Tv && SeasonNumber is { } number
            && Cache.Artwork(true, m.Id)?.SeasonPosters.GetValueOrDefault(number) is { } known) seasonPoster = known;
        // Online poster first; the local poster shown by ShowDetails stays as the fallback.
        if ((Picture(seasonPoster, "w342", 240) ?? Picture(m.Poster, "w342", 240)) is { } poster) _poster.Source = poster;
        if (!_lowEnd) _backdrop.Source = Picture(m.Backdrop, "w1280", 480);
        if (_poster.Source is null) _online.Text += "\n\nNo artwork saved yet. Use Refresh artwork.";
        if (m.Tv) ShowEpisodes(season);
    }

    private void ShowEpisodes(SeasonInfo? season)
    {
        if (SeasonNumber is not { } number) return;
        void Line(string text, bool strong = false) => _episodes.Children.Add(new TextBlock
        { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 0, 0, 6) });

        if (season is null) { Line($"{SeasonName(number)}: choose Load season info for episode details."); return; }
        Line($"{(season.Name.Length > 0 ? season.Name : SeasonName(number))} · {season.Episodes.Count} episodes"
            + (season.AirDate.Length > 0 ? $" · {season.AirDate}" : ""), true);
        if (season.Overview.Length > 0) Line(season.Overview);
        if (Selected is not { Kind: TitleKind.Episode } t) return;
        foreach (var n in t.Episodes ?? [])
        {
            if (season.Episode(n) is not { } e) { Line($"Episode {n}: no TMDb record."); continue; }
            Line($"E{n:00}  {e.Name}", true);
            if (!_lowEnd && Picture(e.Still, "w300", 300) is { } still) _episodes.Children.Add(new Image { Source = still, Margin = new Thickness(0, 0, 0, 6) });
            var facts = string.Join(" · ", new[] { e.AirDate, e.Runtime > 0 ? $"{e.Runtime} min" : "", e.Rating > 0 ? $"★ {e.Rating:0.0}" : "" }.Where(x => x.Length > 0));
            if (facts.Length > 0) Line(facts);
            if (e.Overview.Length > 0) Line(e.Overview);
        }
    }

    private BitmapImage? Picture(string? path, string size, int width) =>
        TmdbClient.ImageFile(path, size, Art) is { } file && File.Exists(file) ? Bitmap(file, width) : null;

    private static BitmapImage? Bitmap(string file, int width)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // refreshed files keep their name
            image.DecodePixelWidth = width;
            image.UriSource = new Uri(Path.GetFullPath(file));
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    /// <summary>One online job at a time, with a status line. A failure never removes saved data.</summary>
    private async void Online(string status, Func<TmdbClient, Task<string>> job)
    {
        if (_busy) return;
        _busy = true;
        _note.Text = status;
        string result;
        try { result = await job(new TmdbClient("")); ShowSide(); }
        catch (TmdbException ex) { result = ex.Message + " Saved details were kept."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { result = "Could not save the online details."; }
        finally { _busy = false; }
        _note.Text = result;
    }

    private void SearchOnline()
    {
        if (Context is not { } t) return;
        if (TmdbClient.Proxy.Length == 0) { MessageBox.Show(this, "Online lookup is not set up in this build.", Title); return; }
        var query = new TextBox { Text = t.Title.Length > 0 ? t.Title : Path.GetFileNameWithoutExtension(t.Path) };
        if (!Ask("Search TMDb for", query)) return;
        Online("Searching TMDb…", async client =>
        {
            var tv = t.Kind == TitleKind.Episode;
            var found = await client.Search(query.Text, tv, tv ? null : t.Year);
            if (found.Count == 0) return "No results.";
            var list = new ListBox { MaxHeight = 300, ItemsSource = found.Select(m => $"{m.Title} ({m.Date})").ToList() };
            if (!Ask("Choose the correct match", list) || list.SelectedIndex < 0) return "No match chosen.";
            var (match, art) = await client.Details(found[list.SelectedIndex]);
            Cache.SaveArtwork(match.Tv, match.Id, art);
            Matches.Save(t, match);
            await client.Image(match.Poster, "w342", Art);
            await client.Image(match.Backdrop, "w1280", Art);
            return "Online details saved.";
        });
    }

    private bool Current(out ParsedTitle title, out OnlineMatch match)
    {
        title = Context!;
        match = Context is { } t ? Matches.Find(t)! : null!;
        if (match is { Id: > 0 }) return true;
        _note.Text = "Choose a title with an online match first (Search online).";
        return false;
    }

    private void RefreshMetadata()
    {
        if (!Current(out var t, out var old)) return;
        var season = SeasonNumber;
        Online("Refreshing details…", async client =>
        {
            var (fresh, art) = await client.Details(old);
            Cache.SaveArtwork(fresh.Tv, fresh.Id, art);
            Matches.Save(t, old.Refreshed(fresh, newArtwork: false));
            if (old.Tv && season is { } n && Cache.Season(old.Id, n) is not null) Cache.SaveSeason(old.Id, await client.Season(old.Id, n));
            return "Details refreshed.";
        });
    }

    private void RefreshArtwork()
    {
        if (!Current(out var t, out var old)) return;
        var season = SeasonNumber;
        var episodes = SeasonEpisodes(season);
        Online("Refreshing artwork…", async client =>
        {
            var (fresh, art) = await client.Details(old);
            var updated = old.Refreshed(fresh, newArtwork: true);
            Cache.SaveArtwork(fresh.Tv, fresh.Id, art);
            Matches.Save(t, updated);
            await client.Image(updated.Poster, "w342", Art, refresh: true);
            await client.Image(updated.Backdrop, "w1280", Art, refresh: true);
            if (old.Tv && season is { } n && Cache.Season(old.Id, n) is { } info) await SeasonImages(client, info, episodes, refresh: true);
            return "Artwork refreshed.";
        });
    }

    private List<int> SeasonEpisodes(int? season) =>
        Series?.Episodes.Where(e => e.Season == season).SelectMany(e => e.Episodes ?? []).Distinct().ToList() ?? [];

    private async Task SeasonImages(TmdbClient client, SeasonInfo info, List<int> local, bool refresh)
    {
        await client.Image(info.Poster, "w342", Art, refresh);
        if (_lowEnd) return;
        foreach (var n in local) await client.Image(info.Episode(n)?.Still, "w300", Art, refresh);
    }

    private void LoadSeason()
    {
        if (!Current(out _, out var match)) return;
        if (!match.Tv || SeasonNumber is not { } number) { _note.Text = "Choose a TV season or episode first."; return; }
        var episodes = SeasonEpisodes(number);
        Online($"Loading {SeasonName(number)}…", async client =>
        {
            var info = Cache.Season(match.Id, number) ?? await client.Season(match.Id, number);
            Cache.SaveSeason(match.Id, info);
            await SeasonImages(client, info, episodes, refresh: false);
            return "Season details saved.";
        });
    }

    private void ChooseImage(bool backdrop)
    {
        if (!Current(out var t, out var match)) return;
        var options = Cache.Artwork(match.Tv, match.Id);
        var paths = backdrop ? options?.Backdrops : options?.Posters;
        if (paths is not { Count: > 0 }) { _note.Text = "No other images saved. Use Refresh artwork first."; return; }
        var size = backdrop ? "w300" : "w185";
        Online("Loading choices…", async client =>
        {
            var tiles = new WrapPanel { Margin = new Thickness(12) };
            var w = new Window { Owner = this, Title = backdrop ? "Choose backdrop" : "Choose poster", Width = 660, Height = 520,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                Content = new ScrollViewer { Content = tiles, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            w.SetResourceReference(BackgroundProperty, "Bg");
            string? chosen = null;
            foreach (var path in paths.Take(_lowEnd ? 6 : 12))
            {
                if (await client.Image(path, size, Art) is not { } file || Bitmap(file, backdrop ? 280 : 130) is not { } bitmap) continue;
                var tile = new Button { Margin = new Thickness(4), Padding = new Thickness(2),
                    Content = new Image { Source = bitmap, Width = backdrop ? 280 : 130, Stretch = Stretch.Uniform } };
                tile.Click += (_, _) => { chosen = path; w.DialogResult = true; };
                tiles.Children.Add(tile);
            }
            if (tiles.Children.Count == 0) return "Images are unavailable right now.";
            if (w.ShowDialog() != true || chosen is null) return "Artwork unchanged.";
            if (await client.Image(chosen, backdrop ? "w1280" : "w342", Art) is null) return "Could not download that image.";
            Matches.Save(t, backdrop ? match with { Backdrop = chosen, BackdropChosen = true } : match with { Poster = chosen, PosterChosen = true });
            return "Artwork saved.";
        });
    }

    private void ClearOnline()
    {
        if (_busy || Context is not { } t) return;
        try { Matches.Clear(t); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _note.Text = "Could not save: " + ex.Message; return; }
        Show_();
    }

    private bool Ask(string caption, Control input)
    {
        var ok = new Button { Content = "OK", IsDefault = true, Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input); panel.Children.Add(ok);
        var w = new Window { Owner = this, Title = "TMDb", Width = 420, SizeToContent = SizeToContent.Height, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ok.Click += (_, _) => w.DialogResult = true;
        return w.ShowDialog() == true;
    }
}
