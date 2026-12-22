using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Cut a range out of one file by stream copy. Rules live in <see cref="ClipRules"/> and the queue.</summary>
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

    /// <summary>How many clips were queued while the window was open.</summary>
    public int Added { get; private set; }

    public ClipWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(700, SystemParameters.WorkArea.Height);
        Streams.ItemsSource = _rows;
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
                if (_initial != null && File.Exists(_initial)) await OpenAsync(_initial);
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private ConversionPreset? Container => Formats.SelectedItem as ConversionPreset;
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
        if (_probe == null || Container is not { } c) { if (_engine != null) Status.Text = "Choose a media file."; return; }
        Chapters.IsEnabled = _probe.ChapterCount > 0;
        var range = Range;
        var badRange = range == null ? "Enter times as HH:MM:SS.fff, MM:SS or seconds." : ClipRules.Validate(range, _probe.Seconds);
        if (badRange == null) Length.Text = "Requested clip length: " + ClipRules.Format(range!.End - range.Start);
        var streams = Picked;
        var settings = new RemuxSettings { Streams = streams.Select(RemuxStreamPick.From).ToArray(), Clip = range };
        var problem = badRange ?? streams.Select(s => RemuxRules.WhyNot(c, s)).FirstOrDefault(w => w != null) ?? RemuxRules.Validate(settings, c);
        var folder = FolderBox.Text.Trim();
        if (problem == null && !(Path.IsPathFullyQualified(folder) && Directory.Exists(folder))) problem = "Choose an existing destination folder.";
        if (problem == null && NameBox.Text.Trim().Length == 0) problem = "Enter a file name.";
        Status.Text = problem ?? $"{streams.Count} stream(s) will be copied into {NameBox.Text.Trim()}{c.Extension} (numbered if taken).";
        AddButton.IsEnabled = problem == null;
    }

    /// <summary>Shows where the copy will really begin, looked up shortly after typing stops.</summary>
    private async Task ShowKeyframeAsync()
    {
        int mine = ++_lookup;
        Keyframes.Text = "";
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
            if (mine != _lookup) return;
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
        var (job, error) = _host.Queue.AddClip(_source, _probe, Picked, c, FolderBox.Text.Trim(), NameBox.Text, range,
            Metadata.IsChecked == true, Chapters.IsChecked == true);
        if (job == null) { Status.Text = error ?? "The clip could not be queued."; return; }
        Added++;
        Status.Text = $"Queued {Path.GetFileName(job.Output)} ({Added} added). Set another range or close.";
    }
}
