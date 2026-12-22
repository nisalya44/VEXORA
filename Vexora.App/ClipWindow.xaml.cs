using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Cut a range out of one file, by stream copy or frame-accurate re-encode. Rules live in Core and the queue.</summary>
public partial class ClipWindow : Window
{
    private sealed class Row(MediaStreamInfo stream) : ObservableObject
    {
        public MediaStreamInfo Stream { get; } = stream;
        public int Index => Stream.Index;
        public string Type => Stream.IsAttachedPicture ? "Cover art" : Stream.Type.ToString();
        public string Details => Stream.Describe();
        public bool CanPick => Stream.Type != MediaStreamType.Data && !Stream.IsAttachedPicture;
        private bool _picked;
        public bool Picked { get => _picked; set => SetProperty(ref _picked, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly CancellationTokenSource _closed = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private string? _source;
    private int _file, _lookup;     // a newer choice wins
    private bool _custom;
    private readonly EncodingPanel _encoding;

    /// <summary>How many clips were queued while the window was open.</summary>
    public int Added { get; private set; }

    public ClipWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(700, SystemParameters.WorkArea.Height);
        Streams.ItemsSource = _rows;
        _encoding = new EncodingPanel(host);
        _encoding.Changed += () => { if (IsLoaded) Refresh(); };
        EncodingSlot.Content = _encoding;
        AudioCodecs.ItemsSource = Enum.GetValues<ClipAudioCodec>();
        AudioCodecs.SelectedIndex = 0;
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, _) = await _host.LoadAsync();
                _engine = engine;
                if (engine == null) { Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save."; return; }
                Formats.ItemsSource = ClipRules.Containers(RemuxRules.Available(_host.Capabilities));
                Formats.SelectedIndex = Formats.Items.Count > 0 ? 0 : -1;
                _encoding.SetPreset(ConversionPresets.All.First(p => p.Id == "mkv"));
                if (_initial != null && File.Exists(_initial)) await OpenAsync(_initial);
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private ConversionPreset? Container => Formats.SelectedItem as ConversionPreset;
    private bool Exact => ExactMode.IsChecked == true;
    private ClipAudioCodec Audio => AudioCodecs.SelectedItem is ClipAudioCodec a ? a : ClipAudioCodec.Aac;
    private MediaStreamInfo? Video => Picked.FirstOrDefault(s => s.Type == MediaStreamType.Video);
    private List<MediaStreamInfo> Picked => _rows.Where(r => r.Picked).Select(r => r.Stream).ToList();

    private async Task OpenAsync(string file)
    {
        if (_engine == null) return;
        int mine = ++_file;
        _source = null; _probe = null; _rows.Clear(); _custom = false;
        SourceText.Text = file;
        Refresh();
        Status.Text = "Reading streams...";
        var engine = _engine;
        SourceProbe? probe = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
        }
        catch (Exception) when (!_closed.IsCancellationRequested) { }
        catch (OperationCanceledException) { return; }
        if (mine != _file || _closed.IsCancellationRequested) return;
        if (probe == null) { Status.Text = "Could not be read as media."; return; }
        _source = file; _probe = probe;
        foreach (var s in probe.Streams.OrderBy(s => s.Index)) _rows.Add(new Row(s));
        SourceText.Text = file + (probe.Seconds is { } d ? "\nDuration: " + ClipRules.Format(d) : "\nDuration unknown");
        FolderBox.Text = Path.GetDirectoryName(file) ?? "";
        NameBox.Text = Path.GetFileNameWithoutExtension(file) + "_clip";
        StartBox.Text = ClipRules.Format(0);
        EndBox.Text = ClipRules.Format(probe.Seconds ?? 0);
        ApplyRecommended();
        await ShowKeyframeAsync();
    }

    private void ApplyRecommended()
    {
        if (_probe != null && Container is { } c)
        {
            var best = ClipRules.Recommended(c, _probe).Select(s => s.Index).ToHashSet();
            if (Exact && _encoding.TryGet(out var chosen, out _))
            {
                var fits = _probe.Streams.Where(s => ExactClipRules.WhyNot(c, s, chosen?.Settings ?? new(), Audio) == null).OrderBy(s => s.Index).ToList();
                var first = fits.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                best = fits.Where(s => s.Type != MediaStreamType.Video || s == first).Select(s => s.Index).ToHashSet();
            }
            foreach (var r in _rows) r.Picked = best.Contains(r.Index);
        }
        Refresh();
    }

    private ClipRange? Range =>
        ClipRules.TryParse(StartBox.Text, out var a) && ClipRules.TryParse(EndBox.Text, out var b) ? new ClipRange(a, b) : null;

    private void Refresh()
    {
        AddButton.IsEnabled = false;
        Length.Text = "";
        ModeNote.Text = Exact
            ? "Re-encoding loses some quality, takes much longer than copying and uses a lot of CPU or GPU. Hardware encoding needs a supported GPU."
            : "Source quality is kept. Video can only begin on a keyframe, so the clip may start a few seconds early.";
        ExactOptions.Visibility = Exact ? Visibility.Visible : Visibility.Collapsed;
        StartSteps.IsEnabled = EndSteps.IsEnabled = Exact && Video != null;
        if (_probe == null || Container is not { } c) { if (_engine != null) Status.Text = "Choose a media file."; return; }
        Chapters.IsEnabled = _probe.ChapterCount > 0;
        var range = Range;
        var badRange = range == null ? "Enter times as HH:MM:SS.fff, MM:SS or seconds." : ClipRules.Validate(range, _probe.Seconds);
        if (badRange == null) Length.Text = "Requested clip length: " + ClipRules.Format(range!.End - range.Start);
        var streams = Picked;
        var settings = new RemuxSettings { Streams = streams.Select(RemuxStreamPick.From).ToArray(), Clip = range, FrameAccurate = Exact, AudioCodec = Audio };
        string? problem = badRange, encodingProblem = null;
        EncodingSelection? encoding = null;
        if (Exact) encoding = Encoding(out encodingProblem);
        problem ??= encodingProblem
            ?? streams.Select(s => Exact ? ExactClipRules.WhyNot(c, s, encoding!.Settings, Audio) : RemuxRules.WhyNot(c, s)).FirstOrDefault(w => w != null)
            ?? RemuxRules.Validate(settings, c);
        if (problem == null && Exact)
            problem = ExactClipRules.Validate(settings, encoding)
                ?? ExactClipRules.WhyUnavailable(c, streams.Select(s => s.Type), encoding!.Settings, Audio, _host.Capabilities);
        var folder = FolderBox.Text.Trim();
        if (problem == null && !(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) problem = "Choose an existing destination folder.";
        if (problem == null && NameBox.Text.Trim().Length == 0) problem = "Enter a file name.";
        var target = $"{NameBox.Text.Trim()}{c.Extension} (numbered if taken).";
        Status.Text = problem ?? (Exact
            ? string.Join(" ", ExactClipRules.Warnings(streams, encoding!.Settings).Prepend($"{streams.Count} stream(s) will be RE-ENCODED or converted into {target}"))
            : $"{streams.Count} stream(s) will be copied into {target}");
        AddButton.IsEnabled = problem == null;
    }

    private EncodingSelection? Encoding(out string? problem)
    {
        if (!_encoding.TryGet(out var chosen, out var why)) { problem = why; return null; }
        problem = null;
        return chosen ?? new EncodingSelection("standard", "Standard", new EncodingSettings());
    }

    /// <summary>Moves a time to the neighbouring frame, read from the file's own timestamps.</summary>
    private async Task StepAsync(TextBox box, object button)
    {
        if (_engine is not { } engine || _probe is not { } probe || _source is not { } file || Video is not { } video
            || !ClipRules.TryParse(box.Text, out var at)) return;
        int direction = int.Parse((string)((Button)button).Tag);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var times = await Task.Run(() => engine.FrameTimesAsync(file, probe, video.Index, Math.Max(0, at - 2), at + 2, limit.Token), limit.Token);
            if (_source != file) return;
            if (ExactClipRules.Step(times, at, direction) is { } time) box.Text = ClipRules.Format(time);
            // One past the last frame is the end of the file.
            else if (direction > 0 && probe.Seconds is { } all) box.Text = ClipRules.Format(all);
            else Status.Text = "No frame information at this position.";
        }
        catch (Exception) { if (!_closed.IsCancellationRequested) Status.Text = "The frame positions could not be read."; }
    }

    private async void StepStart(object s, RoutedEventArgs e) => await StepAsync(StartBox, s);
    private async void StepEnd(object s, RoutedEventArgs e) => await StepAsync(EndBox, s);
    private async void ModeChanged(object s, RoutedEventArgs e) { if (_custom) Refresh(); else ApplyRecommended(); await ShowKeyframeAsync(); }
    private void OptionsChanged(object s, SelectionChangedEventArgs e) { if (IsInitialized && _encoding != null) Refresh(); }

    /// <summary>Shows where the copy will really begin, looked up shortly after typing stops.</summary>
    private async Task ShowKeyframeAsync()
    {
        int mine = ++_lookup;
        Keyframes.Text = "";
        if (Exact) return;
        if (_engine is not { } engine || _probe is not { } probe || _source is not { } file
            || !ClipRules.TryParse(StartBox.Text, out var start) || start >= (probe.Seconds ?? 0)) return;
        var video = Picked.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video == null) { Keyframes.Text = "No video selected: sound starts within one audio packet of your start."; return; }
        try
        {
            await Task.Delay(400, _closed.Token);
            if (mine != _lookup) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var key = await Task.Run(() => engine.KeyframeBeforeAsync(file, probe, video.Index, start, limit.Token), limit.Token);
            if (mine != _lookup || Exact) return;
            Keyframes.Text = key == null ? "No keyframe found before this start; the job would fail."
                : $"The clip will begin at about {ClipRules.Format(key.Pts)} (keyframe), {Math.Max(0, start - key.Pts):0.0}s before your start.";
        }
        catch (Exception) { if (mine == _lookup && !_closed.IsCancellationRequested) Keyframes.Text = "The keyframe position could not be read."; }
    }

    private async void RangeChanged(object s, TextChangedEventArgs e) { Refresh(); await ShowKeyframeAsync(); }
    private async void PickClicked(object s, RoutedEventArgs e) { _custom = true; Refresh(); await ShowKeyframeAsync(); }
    private async void FormatChanged(object s, SelectionChangedEventArgs e) { if (_custom) Refresh(); else ApplyRecommended(); await ShowKeyframeAsync(); }
    private void NameChanged(object s, TextChangedEventArgs e) => Refresh();

    private async void SelectFile(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Media files|*.mp4;*.mkv;*.mov;*.webm;*.ts;*.m2ts;*.m4v;*.avi;*.m4a;*.mka;*.mp3;*.aac;*.ogg;*.opus|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try { await OpenAsync(d.FileName); }
        catch (Exception ex) { Status.Text = "The file could not be opened: " + ex.Message; }
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void AddJob(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null || Container is not { } c || Range is not { } range) return;
        EncodingSelection? encoding = null;
        if (Exact && (encoding = Encoding(out var why)) == null) { Status.Text = why; return; }
        var (job, error) = _host.Queue.AddClip(_source, _probe, Picked, c, FolderBox.Text.Trim(), NameBox.Text, range,
            Metadata.IsChecked == true, Chapters.IsChecked == true, encoding, Audio);
        if (job == null) { Status.Text = error ?? "The clip could not be queued."; return; }
        Added++;
        Status.Text = $"Queued {Path.GetFileName(job.Output)} ({Added} added). Set another range or close.";
    }
}
