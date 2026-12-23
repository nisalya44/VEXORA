using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public sealed partial class MoviesTvWindow
{
    private string _data = "";
    private static string Key(ParsedTitle t) => t.Kind == TitleKind.Episode ? "tv:" + t.Title : t.Path;

    private async void SearchOnline()
    {
        if (Selected is not { } t) return;
        try
        {
            var keys = new SubtitleKeyStore(_data);
            var token = keys.Get("tmdb");
            if (token is null)
            {
                var box = new PasswordBox();
                if (!Ask("Paste your TMDb API Read Access Token (themoviedb.org > Settings > API)", box) || box.Password.Length == 0) return;
                keys.Set("tmdb", token = box.Password.Trim());
            }
            var query = new TextBox { Text = t.Title.Length > 0 ? t.Title : Path.GetFileNameWithoutExtension(t.Path) };
            if (!Ask("Search TMDb for", query)) return;
            var client = new TmdbClient(token);
            var tv = t.Kind == TitleKind.Episode;
            var found = await client.Search(query.Text, tv, tv ? null : t.Year);
            if (found.Count == 0) { MessageBox.Show(this, "No results.", Title); return; }
            var list = new ListBox { MaxHeight = 300, ItemsSource = found.Select(m => $"{m.Title} ({m.Date})").ToList() };
            if (!Ask("Choose the correct match", list) || list.SelectedIndex < 0) return;
            var match = await client.Details(found[list.SelectedIndex]);
            await client.Poster(match.Poster, Path.Combine(_data, "tmdb-art"));
            new OnlineMatchStore(_data).Set(Key(t), match);
            ShowOnline();
        }
        catch (TmdbException ex) { MessageBox.Show(this, ex.Message + " To change the token, use Forget TMDb token.", Title); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { MessageBox.Show(this, "Could not save the online details.", Title); }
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

    private void ShowOnline()
    {
        if (Selected is not { } t || !new OnlineMatchStore(_data).Load().TryGetValue(Key(t), out var m)) return;
        _details.Text = $"{m.Title} ({m.Date})\nTMDb {m.Rating:0.0}/10\n{m.Extra}\n\n{m.Overview}\n\nThis product uses the TMDB API but is not endorsed or certified by TMDB.";
        var art = m.Poster is null ? null : Path.Combine(_data, "tmdb-art", m.Poster.TrimStart('/'));
        if (!File.Exists(art)) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 200;
            image.UriSource = new Uri(art!); image.EndInit();
            _poster.Source = image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException) { }
    }
}
