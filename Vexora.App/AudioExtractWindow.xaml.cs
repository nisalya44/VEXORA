using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Pick audio tracks from one or more files. Rules live in <see cref="AudioRules"/> and the queue.</summary>
public partial class AudioExtractWindow : Window
{
    private sealed record Choice<T>(T Value, string Label) { public override string ToString() => Label; }

    private sealed class Row(string file, AudioTrackInfo? track, string details) : ObservableObject
    {
        public string File { get; } = file;
        public AudioTrackInfo? Track { get; } = track;
        public string Name => Path.GetFileName(File);
        public string Details { get; } = details;
        public bool CanPick => Track != null;
        private bool _picked;
        public bool Picked { get => _picked; set => SetProperty(ref _picked, value); }
    }

    private readonly ConversionHost _host;
    private readonly IReadOnlyList<string> _initial;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private int _pending;

    public AudioExtractWindow(ConversionHost host, IReadOnlyList<string> files)
    {
        InitializeComponent();
        _host = host;
        _initial = files;
        Height = Math.Min(640, SystemParameters.WorkArea.Height);
        Tracks.ItemsSource = _rows;
        Fill(Channels, new[] { (AudioChannels.Original, "Preserve original"), (AudioChannels.Mono, "Mono"), (AudioChannels.Stereo, "Stereo") });
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, presets) = await _host.LoadAsync();
                _engine = engine;
                Formats.ItemsSource = presets.Where(AudioRules.IsAudioFormat).ToList();
                Formats.SelectedIndex = Formats.Items.Count > 0 ? 0 : -1;
                if (engine == null) Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save.";
                else await AddSourcesAsync(_initial);
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private async Task AddSourcesAsync(IReadOnlyList<string> files)
    {
        if (_engine == null) return;
        var added = files.Where(f => File.Exists(f) && _files.Add(f)).ToList();
        if (added.Count == 0) return;
        if (FolderBox.Text.Length == 0) FolderBox.Text = Path.GetDirectoryName(added[0]) ?? "";
        _pending += added.Count;
        Refresh();
        try
        {
            await _reading.WaitAsync(_closed.Token);       // one ffprobe at a time
            try
            {
                foreach (var file in added)
                {
                    _closed.Token.ThrowIfCancellationRequested();
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    SourceProbe? probe = null;
                    try { probe = await _engine.ProbeAsync(file, limit.Token); }
                    catch (Exception) when (!_closed.IsCancellationRequested) { }
                    if (probe == null) _rows.Add(new Row(file, null, "Could not be read as media"));
                    else if (probe.AudioTracks.Count == 0) _rows.Add(new Row(file, null, "No audio tracks in this file"));
                    else foreach (var t in probe.AudioTracks)
                        _rows.Add(new Row(file, t, t.Describe()) { Picked = probe.AudioTracks.Count == 1 });
                    _pending--;
                    Refresh();
                }
            }
            finally { _reading.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private void Refresh()
    {
        int picked = _rows.Count(r => r.Picked);
        AddButton.IsEnabled = picked > 0 && _pending == 0 && Formats.SelectedItem != null && Directory.Exists(FolderBox.Text.Trim());
        if (_engine != null)
            Status.Text = _pending > 0 ? $"Reading {_pending} file(s)..." : $"{picked} track(s) selected from {_files.Count} file(s).";
    }

    private void FormatChanged(object s, SelectionChangedEventArgs e)
    {
        if (Formats.SelectedItem is not ConversionPreset p) return;
        var bitrates = new List<(int, string)> { (0, "Format default") };
        if (EncodingRules.AudioBitrateApplies(p)) bitrates.AddRange(EncodingRules.AudioRates.Select(k => (k, k + " kbps")));
        Fill(Bitrates, bitrates);
        Bitrates.IsEnabled = EncodingRules.AudioBitrateApplies(p);
        Fill(Rates, AudioRules.RatesFor(p).Select(r => (r, r == 0 ? "Auto / original" : r + " Hz")));
        Artwork.IsEnabled = AudioRules.ArtworkSupported(p);
        Refresh();
    }

    private async void SelectFiles(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = "Media files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.wmv;*.flv;*.ts;*.m4v;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (d.ShowDialog(this) == true) await AddSourcesAsync(d.FileNames);
    }

    private void SelectAll(object s, RoutedEventArgs e) { foreach (var r in _rows) r.Picked = r.CanPick; Refresh(); }
    private void SelectNone(object s, RoutedEventArgs e) { foreach (var r in _rows) r.Picked = false; Refresh(); }
    private void PickClicked(object s, RoutedEventArgs e) => Refresh();
    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();
    private void HighlightChanged(object s, SelectionChangedEventArgs e) =>
        Preview.Text = Tracks.SelectedItem is Row r ? r.File + "\n" + r.Details : "";

    private void RemoveFiles(object s, RoutedEventArgs e)
    {
        var gone = Tracks.SelectedItems.Cast<Row>().Select(r => r.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows.Where(r => gone.Contains(r.File)).ToList()) _rows.Remove(r);
        _files.ExceptWith(gone);
        Refresh();
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void AddJobs(object s, RoutedEventArgs e)
    {
        if (Formats.SelectedItem is not ConversionPreset preset) return;
        int kbps = Value<int>(Bitrates);
        var encoding = kbps == 0 ? null : new EncodingSelection("audio-export", $"{kbps} kbps", new EncodingSettings { AudioKbps = kbps });
        var options = new AudioExportSettings
        {
            SampleRate = Value<int>(Rates), Channels = Value<AudioChannels>(Channels),
            KeepMetadata = Metadata.IsChecked == true, KeepArtwork = Artwork.IsChecked == true,
        };
        var picked = _rows.Where(r => r.Picked && r.Track != null).Select(r => (r.File, r.Track!)).ToList();
        var (added, rejected) = _host.Queue.AddExtraction(picked, preset, FolderBox.Text.Trim(), options, encoding);
        if (rejected.Count > 0)
        {
            var lines = rejected.Take(12).Select(r => $"{Path.GetFileName(r.Source)}: {r.Reason}");
            MessageBox.Show(this, $"Added {added}. Not added {rejected.Count}:\n\n{string.Join('\n', lines)}{(rejected.Count > 12 ? "\n..." : "")}", "Audio Extraction");
        }
        if (added > 0) DialogResult = true;
    }

    private static void Fill<T>(ComboBox box, IEnumerable<(T Value, string Label)> items)
    {
        box.ItemsSource = items.Select(i => new Choice<T>(i.Value, i.Label)).ToList();
        box.SelectedIndex = 0;
    }
    private static T Value<T>(ComboBox box) => box.SelectedItem is Choice<T> c ? c.Value : default!;
}
