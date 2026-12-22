using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Profile picker, advanced settings and profile management. Rules stay in Core.</summary>
internal sealed class EncodingPanel : StackPanel
{
    private sealed record Choice<T>(T Value, string Label) { public override string ToString() => Label; }

    private const string DefaultLabel = "Standard (format default)";
    private readonly ConversionHost _host;
    private ConversionPreset? _preset;
    /// <summary>Raised when the chosen settings change.</summary>
    public event Action? Changed;
    private bool _loading, _edited;

    private readonly ComboBox _profiles = new(), _codec = new(), _rate = new(), _resolution = new(), _fps = new(), _speed = new(), _audio = new(), _hardware = new();
    private readonly TextBox _quality = new(), _mbps = new(), _width = new(), _height = new(), _name = new();
    private readonly TextBlock _description = Note(), _summary = Note(), _message = Note();
    private readonly StackPanel _video = new();
    private readonly CheckBox _upscale = new() { Content = "Upscale smaller videos" };
    private readonly Button _update, _delete;

    public EncodingPanel(ConversionHost host)
    {
        _host = host;
        var title = new TextBlock { Text = "ENCODING PROFILE" };
        title.SetResourceReference(StyleProperty, "SectionLabel");
        Children.Add(title);
        _profiles.Margin = new Thickness(0, 4, 0, 4);
        Children.Add(_profiles);
        Children.Add(_description);
        Children.Add(_summary);

        Fill(_codec, (VideoCodec.H264, "H.264"), (VideoCodec.H265, "H.265 / HEVC"), (VideoCodec.Av1, "AV1"));
        Fill(_rate, (RateControl.Quality, "Constant quality"), (RateControl.Bitrate, "Target bitrate"));
        Fill(_resolution, (VideoResolution.Original, "Original"), (VideoResolution.P2160, "2160p (4K)"), (VideoResolution.P1440, "1440p"),
            (VideoResolution.P1080, "1080p"), (VideoResolution.P720, "720p"), (VideoResolution.P480, "480p"), (VideoResolution.Custom, "Custom"));
        Fill(_fps, EncodingRules.FrameRates.Select(f => (f, f == 0 ? "Keep original" : f + " FPS")).ToArray());
        Fill(_speed, (EncodeSpeed.Fastest, "Fastest"), (EncodeSpeed.Fast, "Fast"), (EncodeSpeed.Medium, "Medium"), (EncodeSpeed.Slow, "Slow"), (EncodeSpeed.Slower, "Slower"));
        Fill(_audio, EncodingRules.AudioRates.Select(k => (k, k + " kbps")).ToArray());
        Fill(_hardware, (HardwarePolicy.SoftwareOnly, "Software only"), (HardwarePolicy.PreferHardware, "Prefer hardware (software fallback)"),
            (HardwarePolicy.RequireHardware, "Require hardware"));

        foreach (var (label, box) in new (string, Control)[] { ("Video codec", _codec), ("Hardware", _hardware), ("Video mode", _rate),
            ("Quality (lower = better)", _quality), ("Bitrate (Mbps)", _mbps), ("Resolution", _resolution), ("Custom width", _width),
            ("Custom height", _height), ("Frame rate", _fps), ("Encoding speed", _speed) })
            _video.Children.Add(Row(label, box));

        _upscale.SetResourceReference(Control.ForegroundProperty, "Text");
        _video.Children.Add(Row("", _upscale));
        _upscale.Click += (_, _) => Edited();

        var advanced = new StackPanel();
        advanced.Children.Add(_video);
        advanced.Children.Add(Row("Audio bitrate", _audio));
        advanced.Children.Add(Row("Profile name", _name));
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Save as new", () => Done(_host.Profiles.Create(_name.Text, Read()!))));
        buttons.Children.Add(_update = Button("Save / rename", () => Done(_host.Profiles.Update(Selected!.Id, _name.Text, Read()!))));
        buttons.Children.Add(Button("Duplicate", () => { if (Selected != null) Done(_host.Profiles.Duplicate(Selected.Id)); }));
        buttons.Children.Add(_delete = Button("Delete", Delete));
        buttons.Children.Add(Button("Reset changes", Load));
        advanced.Children.Add(buttons);
        advanced.Children.Add(_message);
        Children.Add(new Expander { Header = "Advanced settings", Content = advanced, Margin = new Thickness(0, 6, 0, 0) });
        ((Expander)Children[^1]).SetResourceReference(Control.ForegroundProperty, "Text");

        _profiles.SelectionChanged += (_, _) => { if (!_loading) Load(); };
        foreach (var c in new[] { _codec, _rate, _resolution, _fps, _speed, _audio, _hardware }) c.SelectionChanged += (_, _) => Edited();
        foreach (var t in new[] { _quality, _mbps, _width, _height }) t.TextChanged += (_, _) => Edited();
    }

    private EncodingProfile? Selected => (_profiles.SelectedItem as Choice<EncodingProfile?>)?.Value;

    public void SetPreset(ConversionPreset? preset)
    {
        Visibility = preset != null && EncodingRules.Applies(preset) ? Visibility.Visible : Visibility.Collapsed;
        // A briefly empty format list must not throw away unsaved edits.
        if (Visibility != Visibility.Visible || preset == _preset) return;
        _preset = preset;
        _video.Visibility = EncodingRules.VideoApplies(preset!) ? Visibility.Visible : Visibility.Collapsed;
        ListProfiles(Selected?.Id);
    }

    /// <summary>False when the values on screen cannot be used; encoding is null for the format default.</summary>
    public bool TryGet(out EncodingSelection? encoding, out string problem)
    {
        encoding = null; problem = "";
        if (Visibility != Visibility.Visible || _preset == null || (Selected == null && !_edited)) return true;
        var s = Read();
        problem = EncodingRules.Validate(s) ?? Encoders.WhyUnavailable(_preset, s!, _host.Capabilities) ?? "";
        if (problem.Length > 0) return false;
        var name = Selected == null ? "Custom settings" : Selected.Name + (_edited ? " (modified)" : "");
        encoding = new(Selected?.Id ?? "unsaved", name, s!);
        return true;
    }

    private void ListProfiles(string? keep)
    {
        if (_preset == null) return;
        var list = new List<Choice<EncodingProfile?>> { new(null, DefaultLabel) };
        list.AddRange(_host.Profiles.Available(_preset, _host.Capabilities).Select(p => new Choice<EncodingProfile?>(p, p.ToString())));
        _loading = true;
        _profiles.ItemsSource = list;
        _profiles.SelectedItem = list.FirstOrDefault(c => c.Value?.Id == keep) ?? list[0];
        _loading = false;
        Load();
        if (keep != null && Selected == null)
            _message.Text = _description.Text = "The chosen profile is not available for this format or FFmpeg. Using the standard settings.";
    }

    private void Load()
    {
        var p = Selected;
        var s = p?.Settings ?? new EncodingSettings();
        var caps = _host.Capabilities;
        // Offer only codecs this FFmpeg can encode by some route.
        var codecs = new[] { (VideoCodec.H264, "H.264"), (VideoCodec.H265, "H.265 / HEVC"), (VideoCodec.Av1, "AV1") }
            .Where(c => Encoders.Candidates(new EncodingSettings { Codec = c.Item1, Hardware = HardwarePolicy.PreferHardware }, caps).Count > 0).ToArray();
        _loading = true;
        Fill(_codec, codecs);
        Select(_codec, s.Codec); Select(_rate, s.Rate); Select(_resolution, s.Resolution); Select(_fps, s.Fps);
        Select(_speed, s.Speed); Select(_audio, s.AudioKbps); Select(_hardware, s.Hardware);
        _upscale.IsChecked = s.AllowUpscale;
        _quality.Text = s.Quality.ToString(CultureInfo.InvariantCulture);
        _mbps.Text = s.VideoMbps.ToString(CultureInfo.InvariantCulture);
        _width.Text = s.Width.ToString(CultureInfo.InvariantCulture);
        _height.Text = s.Height.ToString(CultureInfo.InvariantCulture);
        _name.Text = p?.Name ?? "";
        _loading = false;
        _edited = false;
        Changed?.Invoke();
        _message.Text = caps.Hardware.Count == 0 ? "No working hardware encoder was detected." : "Working hardware encoders: " + string.Join(", ", caps.Hardware);
        _update.IsEnabled = _delete.IsEnabled = p is { BuiltIn: false };
        Show();
    }

    private void Edited() { if (_loading) return; _edited = true; Show(); Changed?.Invoke(); }

    private void Show()
    {
        bool bitrate = Value<RateControl>(_rate) == RateControl.Bitrate, custom = Value<VideoResolution>(_resolution) == VideoResolution.Custom;
        _quality.IsEnabled = !bitrate; _mbps.IsEnabled = bitrate; _width.IsEnabled = _height.IsEnabled = custom;
        var p = Selected;
        _description.Text = p?.Description ?? "VEXORA's usual settings for this format.";
        if (_preset == null || (p == null && !_edited)) { _summary.Text = ""; return; }
        var s = Read();
        _summary.Text = EncodingRules.Validate(s) ?? EncodingRules.Summary(s!, _preset);
    }

    // Unreadable numbers become out-of-range values, which validation then reports.
    private EncodingSettings Read()
    {
        static int Int(TextBox t) => int.TryParse(t.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;
        return new EncodingSettings
        {
            Codec = Value<VideoCodec>(_codec), Rate = Value<RateControl>(_rate), Resolution = Value<VideoResolution>(_resolution),
            Fps = Value<int>(_fps), Speed = Value<EncodeSpeed>(_speed), AudioKbps = Value<int>(_audio), Hardware = Value<HardwarePolicy>(_hardware),
            AllowUpscale = _upscale.IsChecked == true,
            Quality = Int(_quality), Width = Int(_width), Height = Int(_height),
            VideoMbps = double.TryParse(_mbps.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : -1,
        };
    }

    private void Delete()
    {
        if (Selected is not { BuiltIn: false } p) return;
        if (MessageBox.Show($"Delete the profile \"{p.Name}\"? Queued jobs keep their settings.", "Encoding profiles",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var error = _host.Profiles.Delete(p.Id);
        if (error != null) _message.Text = error; else ListProfiles(null);
    }

    private void Done((EncodingProfile? Profile, string? Error) result)
    {
        if (result.Profile == null) _message.Text = result.Error;
        else ListProfiles(result.Profile.Id);
    }

    private static void Fill<T>(ComboBox box, params (T Value, string Label)[] items) => box.ItemsSource = items.Select(i => new Choice<T>(i.Value, i.Label)).ToList();
    private static void Select<T>(ComboBox box, T value)
    {
        var items = box.Items.Cast<Choice<T>>().ToList();
        box.SelectedItem = items.FirstOrDefault(c => Equals(c.Value, value)) ?? items.FirstOrDefault();
    }
    private static T Value<T>(ComboBox box) => box.SelectedItem is Choice<T> c ? c.Value : default!;

    private static TextBlock Note()
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    private static DockPanel Row(string label, Control control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var text = new TextBlock { Text = label, Width = 170, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(text, Dock.Left);
        row.Children.Add(text);
        row.Children.Add(control);
        return row;
    }

    private static Button Button(string label, Action click)
    {
        var b = new Button { Content = label, Margin = new Thickness(0, 8, 0, 0) };
        b.SetResourceReference(StyleProperty, "PillButton");
        b.Click += (_, _) => click();
        return b;
    }
}
