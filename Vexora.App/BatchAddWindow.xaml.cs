using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Review files before they join the queue.</summary>
public partial class BatchAddWindow : Window
{
    private sealed class Item(string path) : ObservableObject
    {
        public string Path { get; } = path;
        public string Name => System.IO.Path.GetFileName(Path);
        public SourceProbe? Probe;
        public bool Read;
        private string _details = "Reading...", _check = "";
        public string Details { get => _details; set => SetProperty(ref _details, value); }
        public string Check { get => _check; set => SetProperty(ref _check, value); }
    }

    private readonly ConversionHost _host;
    private readonly ObservableCollection<Item> _items = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private readonly EncodingPanel _encoding;

    public BatchAddWindow(ConversionHost host)
    {
        InitializeComponent();
        _host = host;
        EncodingHost.Content = _encoding = new EncodingPanel(host);
        Height = Math.Min(680, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _items;
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, presets) = await _host.LoadAsync();
                _engine = engine;
                Presets.ItemsSource = presets;
                Presets.SelectedIndex = presets.Count > 0 ? 0 : -1;
                if (engine == null) Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save.";
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
            Refresh();
        };
    }

    private async void SelectFiles(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = "Media files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.wmv;*.flv;*.ts;*.m4v;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (d.ShowDialog(this) != true || _engine == null) return;
        var added = d.FileNames.Where(f => !_items.Any(i => string.Equals(i.Path, f, StringComparison.OrdinalIgnoreCase)))
            .Select(f => new Item(f)).ToList();
        foreach (var item in added) _items.Add(item);
        if (FolderBox.Text.Length == 0 && added.Count > 0) FolderBox.Text = Path.GetDirectoryName(added[0].Path) ?? "";
        Refresh();
        try
        {
            await _reading.WaitAsync(_closed.Token);       // one ffprobe at a time
            try
            {
                foreach (var item in added)
                {
                    _closed.Token.ThrowIfCancellationRequested();
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    try { item.Probe = await _engine.ProbeAsync(item.Path, limit.Token); }
                    catch (Exception) when (!_closed.IsCancellationRequested) { item.Probe = null; }
                    item.Read = true;
                    item.Details = item.Probe?.Summary ?? "Could not be read as media";
                    Refresh();
                }
            }
            finally { _reading.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private void Refresh()
    {
        var preset = Presets.SelectedItem as ConversionPreset;
        _encoding.SetPreset(preset);
        int ready = 0, unread = 0;
        foreach (var i in _items)
        {
            if (!i.Read) { unread++; i.Check = ""; continue; }
            bool fits = preset != null && i.Probe != null && ConversionPresets.Fits(preset, i.Probe);
            i.Check = i.Probe == null ? "Unreadable" : preset == null ? "" : fits ? "Ready" : preset.FromAudio ? "Not audio-only" : preset.Video ? "No video track" : "No audio track";
            if (fits) ready++;
        }
        AddButton.IsEnabled = ready > 0 && unread == 0 && Directory.Exists(FolderBox.Text.Trim());
        if (_items.Count > 0) Status.Text = unread > 0 ? $"Reading {unread} file(s)..." : $"{ready} of {_items.Count} file(s) can be converted.";
    }

    private void PresetChanged(object s, SelectionChangedEventArgs e) => Refresh();
    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();

    private void RemoveSelected(object s, RoutedEventArgs e)
    {
        foreach (var i in Files.SelectedItems.Cast<Item>().ToList()) _items.Remove(i);
        Refresh();
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void ExtractAudio(object s, RoutedEventArgs e)
    {
        if (new AudioExtractWindow(_host, _items.Select(i => i.Path).ToList()) { Owner = this }.ShowDialog() == true) DialogResult = true;
    }

    private void AddFiles(object s, RoutedEventArgs e)
    {
        if (Presets.SelectedItem is not ConversionPreset preset) return;
        if (!_encoding.TryGet(out var encoding, out var problem)) { Status.Text = problem; return; }
        var (added, rejected) = _host.Queue.AddBatch(_items.Select(i => (i.Path, i.Probe)).ToList(), preset, FolderBox.Text.Trim(), encoding);
        if (rejected.Count > 0)
        {
            var lines = rejected.Take(12).Select(r => $"{Path.GetFileName(r.Source)}: {r.Reason}");
            MessageBox.Show(this, $"Added {added}. Not added {rejected.Count}:\n\n{string.Join('\n', lines)}{(rejected.Count > 12 ? "\n..." : "")}", "Add files");
        }
        if (added > 0) DialogResult = true;
    }
}
