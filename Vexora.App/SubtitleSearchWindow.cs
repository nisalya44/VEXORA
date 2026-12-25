using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Language choice, online search, results and installation for the one video it was opened for.</summary>
public sealed class SubtitleSearchWindow : Window
{
    private static readonly HttpClient Client = SubtitleHttp.CreateClient();

    /// <summary>VEXORA's own OpenSubtitles key, when the build includes one. One key per application is what OpenSubtitles asks for.</summary>
    internal static readonly string? BuiltInKey = ReadBuiltInKey("OpenSubtitles.ApiKey");
    internal static readonly string? BuiltInSubdlKey = ReadBuiltInKey("SubDL.ApiKey");

    private static string? ReadBuiltInKey(string name)
    {
        using var stream = typeof(SubtitleSearchWindow).Assembly.GetManifestResourceStream(name);
        if (stream == null) return null;
        var key = new StreamReader(stream).ReadToEnd().Trim();
        return key.Length > 0 ? key : null;
    }

    private readonly string _video;
    private readonly IPlayer _player;
    private readonly AvManager _av;
    private readonly SubtitleKeyStore _keys;
    private readonly SubtitleProviderManager _manager;
    private readonly Func<string?> _currentVideo;
    private readonly ComboBox _language = new() { Width = 180, Height = 30, ItemsSource = SubtitleLanguages.All };
    private readonly ListBox _results = new() { Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TextBlock _providers = Note(), _message = Note();
    private readonly ProgressBar _progress = new() { Height = 4, IsIndeterminate = true, Visibility = Visibility.Hidden, Margin = new Thickness(0, 6, 0, 6) };
    private readonly Button _search, _cancel, _install;
    private readonly Dictionary<string, string> _status = new();
    private CancellationTokenSource? _searching, _installing;
    private SubtitleSearchRequest? _request;

    public SubtitleSearchWindow(string video, IPlayer player, AvManager av, SubtitleKeyStore keys, Func<string?> currentVideo)
    {
        _video = video; _player = player; _av = av; _keys = keys; _currentVideo = currentVideo;
        _manager = new SubtitleProviderManager(new ISubtitleProvider[]
        {
            new PodnapisiProvider(Client),
            new OpenSubtitlesProvider(Client, () => BuiltInKey ?? _keys.Get("OpenSubtitles")),
            new SubdlProvider(Client, () => BuiltInSubdlKey ?? _keys.Get("SubDL"), shared: BuiltInSubdlKey != null),
            new Addic7edProvider(Client)
        });
        Title = "Find subtitles - VEXORA"; Width = 840; Height = 680; MinWidth = 700; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");

        _search = Pill("Search", async () => await SearchAsync()); _search.IsEnabled = false;
        _cancel = Pill("Cancel search", () => _searching?.Cancel()); _cancel.IsEnabled = false;
        _install = Pill("Download and use", async () => await InstallAsync()); _install.IsEnabled = false;
        _language.SelectionChanged += async (_, _) => await SearchAsync();     // nothing is searched before a language is picked
        _results.SelectionChanged += (_, _) => _install.IsEnabled = _results.SelectedItem != null && _installing == null;

        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Find subtitles", FontSize = 20, FontWeight = FontWeights.Bold });
        top.Children.Add(Note(Path.GetFileName(video)));
        var bar = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        bar.Children.Add(new TextBlock { Text = "Language", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        bar.Children.Add(_language); bar.Children.Add(_search); bar.Children.Add(_cancel);
        if (BuiltInKey == null || BuiltInSubdlKey == null)
            bar.Children.Add(Pill(BuiltInKey == null ? "OpenSubtitles / SubDL keys..." : "Add SubDL key...", EditKeys));
        top.Children.Add(bar); top.Children.Add(_progress); top.Children.Add(_providers);

        var bottom = new StackPanel();
        bottom.Children.Add(_message);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        _install.SetResourceReference(StyleProperty, "AccentButton");
        actions.Children.Add(_install);
        actions.Children.Add(Pill("Close", Close));
        var sites = new WrapPanel();
        foreach (var (name, url) in SubtitleSites.All)
        {
            var b = Pill(name, () => OpenSite(name, url));
            b.Margin = new Thickness(0, 6, 6, 0);
            sites.Children.Add(b);
        }
        bottom.Children.Add(new TextBlock { Text = "More subtitle websites (opens your browser)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        bottom.Children.Add(sites);
        bottom.Children.Add(actions);

        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top); root.Children.Add(bottom); root.Children.Add(_results);
        Content = root;
        _message.Text = "Choose a language to start searching.";
        Closed += (_, _) => { _searching?.Cancel(); _installing?.Cancel(); };
    }

    private static TextBlock Note(string text = "")
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    private static Button Pill(string text, Action click)
    {
        var b = new Button { Content = text };
        b.SetResourceReference(StyleProperty, "PillButton");
        b.Click += (_, _) => click();
        return b;
    }

    private bool SameVideo => string.Equals(_currentVideo(), _video, StringComparison.OrdinalIgnoreCase);

    private async Task SearchAsync()
    {
        if (_language.SelectedItem is not SubtitleLanguage language) return;
        _searching?.Cancel();
        var search = _searching = new CancellationTokenSource();
        _results.Items.Clear(); _status.Clear();
        foreach (var p in _manager.Providers.Where(p => !p.IsConfigured)) _status[p.Name] = "needs your free API key";
        ShowStatus();
        _progress.Visibility = Visibility.Visible; _cancel.IsEnabled = true; _search.IsEnabled = false;
        _message.Text = "Searching...";
        try
        {
            var (size, hash) = await Task.Run(() =>
            {
                using var file = new FileStream(_video, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return (file.Length, MovieHash.Compute(file));
            }, search.Token);
            var request = _request = new SubtitleSearchRequest(_video, Path.GetFileName(_video), size, hash, language.Code);
            var found = await _manager.SearchAsync(request, (status, soFar) =>
            {
                if (search != _searching || search.IsCancellationRequested) return;
                _status[status.Provider] = status.Text;
                ShowStatus();
                Render(soFar);
            }, search.Token);
            if (search != _searching) return;
            Render(found);
            _message.Text = found.Count == 0 ? "No matching subtitles found. Check the provider status above, or try a website below."
                : found[0].Level == MatchLevel.Hash ? "Hash matches are listed first. Pick one and press Download and use."
                : "No hash match: these are judged by file name, so check the timing after loading.";
        }
        catch (OperationCanceledException) { if (search == _searching) _message.Text = "Search cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (search == _searching) _message.Text = "The video file could not be read: " + ex.Message; }
        finally
        {
            if (search == _searching) { _progress.Visibility = Visibility.Hidden; _cancel.IsEnabled = false; _search.IsEnabled = true; _search.Content = "Refresh"; }
        }
    }

    private void ShowStatus() => _providers.Text = string.Join("     ", _status.Select(s => s.Key + ": " + s.Value));

    private async void EditKeys()
    {
        if (new SubtitleKeysWindow(_keys) { Owner = this }.ShowDialog() == true) await SearchAsync();
    }

    private void Render(IReadOnlyList<SubtitleSearchResult> results)
    {
        var selected = (_results.SelectedItem as ListBoxItem)?.Tag as SubtitleSearchResult;
        _results.Items.Clear();
        foreach (var r in results)
        {
            var panel = new StackPanel { Margin = new Thickness(4, 6, 4, 6) };
            var level = new TextBlock { Text = r.LevelText, FontWeight = FontWeights.Bold };
            if (r.Level >= MatchLevel.ExactName) level.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            panel.Children.Add(level);
            panel.Children.Add(new TextBlock { Text = r.ReleaseName, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(Note(r.Details));
            panel.Children.Add(Note(r.Reason));
            var item = new ListBoxItem { Content = panel, Tag = r, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            item.SetResourceReference(StyleProperty, "PlaylistItem");
            _results.Items.Add(item);
            if (selected != null && selected.Provider == r.Provider && selected.DownloadKey == r.DownloadKey) _results.SelectedItem = item;
        }
    }

    private async Task InstallAsync()
    {
        if (_installing != null || _request is not { } request || (_results.SelectedItem as ListBoxItem)?.Tag is not SubtitleSearchResult result) return;
        var install = _installing = new CancellationTokenSource();
        _install.IsEnabled = false; _progress.Visibility = Visibility.Visible;
        _message.Text = "Downloading from " + result.Provider + "...";
        try
        {
            var file = await _manager.DownloadAsync(result, request, install.Token);
            install.Token.ThrowIfCancellationRequested();
            if (!SameVideo) { _message.Text = "Another video is playing now, so nothing was saved."; return; }
            var saved = Save(file, request.Language);
            if (saved == null) { _message.Text = "The subtitle was not saved."; return; }

            int before = _player.SubtitleTracks.Count(t => t.Id >= 0);
            if (!_av.AddSubtitleFile(saved)) { _message.Text = "Saved as " + saved + ", but the player did not accept it."; return; }
            for (int i = 0; i < 40 && _player.SubtitleTracks.Count(t => t.Id >= 0) <= before; i++) await Task.Delay(100);
            _av.RefreshTracks();
            _message.Text = _player.SubtitleTracks.Count(t => t.Id >= 0) > before
                ? "Loaded " + Path.GetFileName(saved) + ". Check the timing; you can close this window."
                : "Saved as " + saved + ", but no new track appeared. Try Add Subtitle File.";
        }
        catch (OperationCanceledException) { _message.Text = "Cancelled."; }
        catch (SubtitleException ex) { _message.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _message.Text = "Could not save the subtitle: " + ex.Message; }
        finally
        {
            _installing = null; _progress.Visibility = Visibility.Hidden;
            _install.IsEnabled = _results.SelectedItem != null;
        }
    }

    /// <summary>Next to the video; if that folder refuses, the user may pick another one.</summary>
    private string? Save(SubtitleFile file, string language)
    {
        try { return SubtitleInstaller.Save(file, _video, language); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (MessageBox.Show(this, "Could not save beside the video:\n" + ex.Message + "\n\nChoose another folder?", "VEXORA",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) return null;
            var dialog = new OpenFolderDialog { Title = "Save the subtitle in" };
            return dialog.ShowDialog(this) == true && SameVideo ? SubtitleInstaller.Save(file, _video, language, dialog.FolderName) : null;
        }
    }

    /// <summary>These sites are not searched inside VEXORA: their own search page opens in the browser.</summary>
    private void OpenSite(string name, string template)
    {
        var release = new SubtitleSearchRequest(_video, Path.GetFileName(_video), 0, null, "en").Release;
        var title = release.Title.Length > 0 ? release.Title : Path.GetFileNameWithoutExtension(_video);
        if (release.Season != null && release.Episode != null) title += $" S{release.Season:00}E{release.Episode:00}";
        else if (release.Year != null) title += " " + release.Year;
        try
        {
            Process.Start(new ProcessStartInfo(SubtitleSites.SearchUrl(template, title)) { UseShellExecute = true });
            _message.Text = "Download from " + name + " in your browser, then use Subtitle > Add Subtitle File.";
        }
        catch (Exception) { _message.Text = "Could not open the browser."; }
    }
}

/// <summary>The user's own provider keys. Saved keys are never shown again; an empty box keeps the saved one.</summary>
public sealed class SubtitleKeysWindow : Window
{
    public SubtitleKeysWindow(SubtitleKeyStore keys)
    {
        Title = "Subtitle API keys - VEXORA"; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        var panel = new StackPanel { Margin = new Thickness(18) };
        var boxes = new List<(string Name, PasswordBox Box, CheckBox Remove)>();
        var names = new List<string>();
        if (SubtitleSearchWindow.BuiltInKey == null) names.Add("OpenSubtitles");
        if (SubtitleSearchWindow.BuiltInSubdlKey == null) names.Add("SubDL");
        foreach (var name in names)
        {
            panel.Children.Add(new TextBlock { Text = name + (keys.Get(name) != null ? "  (key saved)" : "  (no key)"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });
            var box = new PasswordBox { Height = 28 };
            var remove = new CheckBox { Content = "Remove saved key", Margin = new Thickness(0, 4, 0, 6) };
            remove.SetResourceReference(ForegroundProperty, "Text");
            panel.Children.Add(box); panel.Children.Add(remove);
            boxes.Add((name, box, remove));
        }
        panel.Children.Add(new TextBlock { Text = "Keys are encrypted for your Windows account and are not part of preference backups.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 6, 0, 10) });
        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        save.SetResourceReference(StyleProperty, "PillButton");
        save.Click += (_, _) =>
        {
            try
            {
                foreach (var (name, box, remove) in boxes)
                    if (remove.IsChecked == true) keys.Set(name, null); else if (box.Password.Trim().Length > 0) keys.Set(name, box.Password);
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not save the keys: " + ex.Message, "VEXORA"); }
        };
        var get = new Button { Content = "Get a free OpenSubtitles key (website)", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
        get.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://www.opensubtitles.com/en/consumers") { UseShellExecute = true }); }
            catch (Exception) { MessageBox.Show(this, "Could not open the browser.", "VEXORA"); }
        };
        if (SubtitleSearchWindow.BuiltInKey == null) panel.Children.Add(get);
        panel.Children.Add(save);
        Content = panel;
    }
}
