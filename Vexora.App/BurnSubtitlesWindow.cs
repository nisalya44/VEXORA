using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Collects a burn-in job and hands it to the shared conversion queue, which shows progress and cancels.</summary>
internal sealed class BurnSubtitlesWindow : Window
{
    private sealed record Item<T>(T Value, string Label) { public override string ToString() => Label; }

    private readonly ConversionHost _host;
    private readonly Action _openQueue;
    private IConversionEngine? _engine;
    private SourceProbe? _probe, _subtitleProbe;
    private BurnFile? _external, _companion;
    private int _videoVersion, _fileVersion;

    private readonly TextBox _video = new() { IsReadOnly = true }, _file = new() { IsReadOnly = true }, _delay = new() { Text = "0" },
        _folder = new(), _name = new(), _size = new() { Text = "18" }, _outline = new() { Text = "1.5" }, _shadow = new() { Text = "0.5" },
        _margin = new() { Text = "14" }, _opacity = new() { Text = "60" };
    private readonly ComboBox _source = new(), _track = new(), _found = new(), _format = new(), _font = new(), _color = new(), _outlineColor = new(), _align = new(), _fileTrack = new();
    private readonly CheckBox _override = new() { Content = "Override the original styling" }, _box = new() { Content = "Background box" },
        _keep = new() { Content = "Also keep this as a selectable track (delay and style do not apply to it)" };
    private readonly StackPanel _embeddedPart = new(), _externalPart = new(), _stylePart = new(), _styleFields = new(), _setup = new();
    private readonly TextBlock _info = Note(), _trackInfo = Note(), _status = Note();
    private readonly Button _add, _start;
    private readonly EncodingPanel _encoding;

    public BurnSubtitlesWindow(ConversionHost host, Action openQueue, string? video)
    {
        _host = host; _openQueue = openQueue;
        Title = "Burn Subtitles"; Width = 620; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanMinimize;
        SetResourceReference(BackgroundProperty, "Bg"); SetResourceReference(ForegroundProperty, "Text");
        foreach (var c in new[] { _override, _box, _keep }) c.SetResourceReference(Control.ForegroundProperty, "Text");
        _encoding = new EncodingPanel(host);

        _setup.Children.Add(Label("VIDEO"));
        _setup.Children.Add(WithButton(_video, "Browse...", BrowseVideo));
        _setup.Children.Add(_info);

        _setup.Children.Add(Label("SUBTITLE SOURCE"));
        _source.ItemsSource = new[] { "Embedded track", "External file" };
        _setup.Children.Add(_source);
        _embeddedPart.Children.Add(Row("Track", _track));
        _embeddedPart.Children.Add(_keep);
        _externalPart.Children.Add(Row("Next to the video", _found));
        _externalPart.Children.Add(WithButton(_file, "Browse...", BrowseFile));
        _externalPart.Children.Add(Row("Track in file", _fileTrack));
        _setup.Children.Add(_embeddedPart);
        _setup.Children.Add(_externalPart);
        _setup.Children.Add(_trackInfo);

        _font.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).Order().ToList();
        _font.SelectedItem = "Arial";
        Colours(_color, "FFFFFF"); Colours(_outlineColor, "000000");
        _align.ItemsSource = new[] { new Item<int>(2, "Bottom centre"), new(1, "Bottom left"), new(3, "Bottom right"), new(5, "Middle"), new(8, "Top centre"), new(7, "Top left"), new(9, "Top right") };
        _align.SelectedIndex = 0;
        foreach (var (label, control) in new (string, UIElement)[] { ("Font", _font), ("Size", _size), ("Text colour", _color), ("Outline / box colour", _outlineColor),
            ("Outline thickness", _outline), ("Shadow", _shadow), ("", _box), ("Box opacity (%)", _opacity), ("Alignment", _align), ("Vertical margin", _margin) })
            _styleFields.Children.Add(Row(label, control));
        _stylePart.Children.Add(_override);
        _stylePart.Children.Add(_styleFields);
        _setup.Children.Add(_stylePart);

        _setup.Children.Add(Row("Delay (seconds, + is later)", _delay));
        _setup.Children.Add(Label("OUTPUT FORMAT"));
        _format.ItemsSource = BurnRules.Formats; _format.SelectedIndex = 0;
        _setup.Children.Add(_format);
        _setup.Children.Add(_encoding);
        _setup.Children.Add(Label("OUTPUT FOLDER"));
        _setup.Children.Add(WithButton(_folder, "Choose...", BrowseFolder));
        _setup.Children.Add(Row("File name", _name));
        var warning = Note();
        warning.Text = "Burning re-encodes the whole video. This can take a long time and may lower picture quality. HDR video is not tone-mapped.";
        _setup.Children.Add(warning);

        _add = Pill("Add to queue", (_, _) => Submit(false));
        _start = Pill("Start", (_, _) => Submit(true));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Pill("Open queue", (_, _) => _openQueue()));
        buttons.Children.Add(_add); buttons.Children.Add(_start);
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(_setup); body.Children.Add(_status); body.Children.Add(buttons);
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };

        _source.SelectionChanged += (_, _) => Refresh();
        _track.SelectionChanged += (_, _) => Refresh();
        _fileTrack.SelectionChanged += (_, _) => Refresh();
        _override.Click += (_, _) => Refresh();
        _format.SelectionChanged += (_, _) => _encoding.SetPreset(_format.SelectedItem as ConversionPreset);
        _found.SelectionChanged += async (_, _) => { if (_found.SelectedItem is Item<string> f) await SetFileAsync(f.Value); };
        _source.SelectedIndex = 0;
        Loaded += async (_, _) =>
        {
            try { (_engine, _, _) = await _host.LoadAsync(); }
            catch (Exception ex) { _status.Text = "FFmpeg could not be used: " + ex.Message; return; }
            if (_engine == null) { _status.Text = "FFmpeg was not found. Set it up in Convert / Save, then reopen this window."; return; }
            _encoding.SetPreset(_format.SelectedItem as ConversionPreset);
            if (video != null && File.Exists(video)) await SetVideoAsync(video);
        };
    }

    private bool External => _source.SelectedIndex == 1;
    private MediaStreamInfo? Chosen => ((External ? _fileTrack : _track).SelectedItem as Item<MediaStreamInfo>)?.Value;

    private async Task<SourceProbe?> ProbeAsync(string path)
    {
        if (_engine == null) return null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { return await _engine.ProbeAsync(path, limit.Token); }
        catch (Exception) { return null; }
    }

    private async Task SetVideoAsync(string path)
    {
        int version = ++_videoVersion;
        ++_fileVersion;
        _video.Text = path; _probe = null; _external = _companion = null; _subtitleProbe = null;
        _file.Text = ""; _fileTrack.ItemsSource = null; _track.ItemsSource = null; _found.ItemsSource = null;
        _info.Text = "Reading..."; Refresh();
        var probe = await ProbeAsync(path);
        if (version != _videoVersion) return;
        _probe = probe;
        _info.Text = probe == null ? "This file could not be read as media." : probe.Summary;
        if (probe != null) _track.ItemsSource = Tracks(probe);      // nothing is preselected on purpose
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        _folder.Text = folder;
        _name.Text = stem + "_subbed";
        for (int n = 2; File.Exists(Path.Combine(folder, _name.Text + ((ConversionPreset)_format.SelectedItem).Extension)); n++) _name.Text = $"{stem}_subbed ({n})";
        try
        {
            // Smart Subtitle Finder saves beside the video by default, so its downloads show up here.
            _found.ItemsSource = Directory.EnumerateFiles(folder)
                .Where(f => Path.GetFileName(f).StartsWith(stem, StringComparison.OrdinalIgnoreCase) && BurnRules.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Select(f => new Item<string>(f, Path.GetFileName(f))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Refresh();
    }

    private async Task SetFileAsync(string path)
    {
        int version = ++_fileVersion;
        _external = _companion = null; _subtitleProbe = null; _fileTrack.ItemsSource = null;
        _file.Text = path; Refresh();
        _trackInfo.Text = "Reading...";
        var read = await Task.Run(() => BurnRules.ReadExternal(path));
        var probe = read.File == null ? null : await ProbeAsync(read.File.Path);
        if (version != _fileVersion) return;
        if (probe == null) { _trackInfo.Text = read.Error ?? "The subtitle file is invalid or unsupported."; return; }
        (_external, _companion, _subtitleProbe) = (read.File, read.Companion, probe);
        var tracks = Tracks(probe);
        _fileTrack.ItemsSource = tracks;
        if (tracks.Count == 1) _fileTrack.SelectedIndex = 0;
        Refresh();
    }

    private List<Item<MediaStreamInfo>> Tracks(SourceProbe probe) => probe.Streams.Where(s => s.Type == MediaStreamType.Subtitle)
        .Select((s, n) => new Item<MediaStreamInfo>(s, $"#{n + 1} (stream {s.Index})  {s.Language ?? "und"}  {s.Title}  [{s.Codec}, {(BurnRules.IsBitmap(s.Codec) ? "picture" : BurnRules.IsText(s.Codec) ? "text" : "unsupported")}]"))
        .ToList();

    private void Refresh()
    {
        if (_add == null) return;
        _embeddedPart.Visibility = External ? Visibility.Collapsed : Visibility.Visible;
        _externalPart.Visibility = External ? Visibility.Visible : Visibility.Collapsed;
        var chosen = Chosen;
        var why = chosen == null ? null : BurnRules.WhyNot(chosen.Codec, _host.Capabilities);
        _trackInfo.Text = why ?? (chosen == null ? (_probe != null && !External && _track.Items.Count == 0 ? "This video has no subtitle tracks." : "Choose a subtitle.")
            : BurnRules.IsBitmap(chosen.Codec) ? "Picture subtitle: it keeps its own look." : "Text subtitle.");
        _stylePart.Visibility = chosen != null && BurnRules.IsText(chosen.Codec) ? Visibility.Visible : Visibility.Collapsed;
        _styleFields.Visibility = _override.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        bool ready = _engine != null && _probe is { HasVideo: true } && chosen != null && why == null && (!External || _external != null);
        _add.IsEnabled = _start.IsEnabled = ready;
    }

    private void Submit(bool runNow)
    {
        if (Chosen is not { } chosen || _probe == null || _format.SelectedItem is not ConversionPreset format) return;
        if (!_encoding.TryGet(out var encoding, out var problem)) { _status.Text = problem; return; }
        if (!Number(_delay, out var delay) || !Number(_size, out var size) || !Number(_outline, out var outline) || !Number(_shadow, out var shadow)
            || !Number(_margin, out var margin) || !Number(_opacity, out var opacity)) { _status.Text = "Check the numbers: one of them is not valid."; return; }
        var name = _name.Text.Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { _status.Text = "The file name is not valid."; return; }
        BurnStyle? style = BurnRules.IsText(chosen.Codec) && _override.IsChecked == true ? new BurnStyle
        {
            Font = _font.SelectedItem as string ?? "Arial", Size = (int)size, Outline = outline, Shadow = shadow, Margin = (int)margin,
            Box = _box.IsChecked == true, BoxOpacity = (int)opacity, Color = ((Item<string>)_color.SelectedItem).Value,
            OutlineColor = ((Item<string>)_outlineColor.SelectedItem).Value, Alignment = ((Item<int>)_align.SelectedItem).Value,
        } : null;
        try
        {
            var request = new ConversionRequest(_video.Text, Path.Combine(_folder.Text.Trim(), name + format.Extension), format)
            {
                Encoding = encoding ?? new("standard", "Standard", new EncodingSettings()),
                Burn = new BurnSettings
                {
                    External = External ? _external : null, Companion = External ? _companion : null, Stream = chosen.Index, Codec = chosen.Codec,
                    Language = External ? null : chosen.Language, SourceSize = new FileInfo(_video.Text).Length, DelaySeconds = delay, Style = style,
                    KeepTrack = !External && _keep.IsChecked == true,
                },
            };
            var (job, error) = _host.Queue.Add(request);       // never overwrites: an existing file is refused
            if (job == null) { _status.Text = error; return; }
            _status.Text = "Added to the conversion queue.";
            if (runNow) { _host.Queue.RunJob(job.Id); _openQueue(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _status.Text = ex.Message; }
    }

    private static bool Number(TextBox box, out double value) =>
        double.TryParse(box.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)
        && double.IsFinite(value);

    private async void BrowseVideo(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.wmv;*.flv;*.ts;*.m2ts;*.m4v;*.mpg|All files|*.*" };
        if (d.ShowDialog(this) == true) await SetVideoAsync(d.FileName);
    }

    private async void BrowseFile(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Subtitle files|" + string.Join(';', BurnRules.Extensions.Select(x => "*" + x)) };
        if (d.ShowDialog(this) == true) await SetFileAsync(d.FileName);
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) _folder.Text = d.FolderName;
    }

    protected override void OnClosing(CancelEventArgs e) { _videoVersion++; _fileVersion++; base.OnClosing(e); }

    private static void Colours(ComboBox box, string selected)
    {
        var list = new[] { new Item<string>("FFFFFF", "White"), new("FFFF00", "Yellow"), new("00FFFF", "Cyan"), new("00FF00", "Green"), new("FF4040", "Red"), new("808080", "Grey"), new("000000", "Black") };
        box.ItemsSource = list;
        box.SelectedItem = list.First(x => x.Value == selected);
    }

    private static TextBlock Note() => new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };

    private static TextBlock Label(string text)
    {
        var t = new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 4) };
        t.SetResourceReference(StyleProperty, "SectionLabel");
        return t;
    }

    private static DockPanel Row(string label, UIElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var text = new TextBlock { Text = label, Width = 170, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(text, Dock.Left);
        row.Children.Add(text); row.Children.Add(control);
        return row;
    }

    private static Button Pill(string text, RoutedEventHandler click)
    {
        var b = new Button { Content = text, Margin = new Thickness(8, 4, 0, 0) };
        b.SetResourceReference(StyleProperty, "PillButton");
        b.Click += click;
        return b;
    }

    private static DockPanel WithButton(TextBox box, string text, RoutedEventHandler click)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var button = Pill(text, click);
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button); row.Children.Add(box);
        return row;
    }
}
