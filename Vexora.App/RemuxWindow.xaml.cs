using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Choose files, streams and a container. Rules live in <see cref="RemuxRules"/>, <see cref="RemuxBatchItem"/> and the queue.</summary>
public partial class RemuxWindow : Window
{
    private sealed class FileRow(string file) : ObservableObject
    {
        public RemuxBatchItem Item { get; } = new(file);
        public string Name => Path.GetFileName(Item.Source);
        private string _state = "Waiting";
        public string State { get => _state; set => SetProperty(ref _state, value); }
    }

    private sealed class Row(MediaStreamInfo stream) : ObservableObject
    {
        public MediaStreamInfo Stream { get; } = stream;
        public int Index => Stream.Index;
        public string Type => Stream.IsAttachedPicture ? "Cover art" : Stream.Type.ToString();
        public string Details => Stream.Describe();
        public bool CanPick => Stream.Type != MediaStreamType.Data;
        private bool _picked;
        public bool Picked { get => _picked; set => SetProperty(ref _picked, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<FileRow> _files = new();
    private readonly ObservableCollection<Row> _rows = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;

    public RemuxWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(680, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _files;
        Streams.ItemsSource = _rows;
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, _) = await _host.LoadAsync();
                _engine = engine;
                if (engine == null) { Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save."; return; }
                Formats.ItemsSource = RemuxRules.Available(_host.Capabilities);
                Formats.SelectedIndex = Formats.Items.Count > 0 ? 0 : -1;
                if (_initial != null && File.Exists(_initial)) await AddSourcesAsync(new[] { _initial });
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private ConversionPreset? Container => Formats.SelectedItem as ConversionPreset;
    private FileRow? Current => Files.SelectedItem as FileRow;

    private async Task AddSourcesAsync(IReadOnlyList<string> files)
    {
        if (_engine == null) return;
        var added = new List<FileRow>();
        foreach (var file in files.Select(Path.GetFullPath))
        {
            if (!File.Exists(file) || _files.Any(f => string.Equals(f.Item.Source, file, StringComparison.OrdinalIgnoreCase))) continue;
            var row = new FileRow(file);
            _files.Add(row);
            added.Add(row);
        }
        if (added.Count == 0) return;
        if (FolderBox.Text.Length == 0) FolderBox.Text = Path.GetDirectoryName(added[0].Item.Source) ?? "";
        if (Current == null) Files.SelectedItem = added[0];
        Refresh();
        var engine = _engine;
        try
        {
            foreach (var row in added)
            {
                await _reading.WaitAsync(_closed.Token);       // one ffprobe at a time
                try
                {
                    if (!_files.Contains(row)) continue;       // removed while waiting
                    row.State = "Reading...";
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    try { row.Item.Probe = await Task.Run(() => engine.ProbeAsync(row.Item.Source, limit.Token), limit.Token); }
                    catch (Exception) when (!_closed.IsCancellationRequested) { }
                    if (row.Item.Probe == null) row.Item.ProbeError = "Could not be read as media.";
                }
                finally { _reading.Release(); }
                if (row == Current) ShowStreams();
                Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Fills the stream list for the highlighted file from its own probe and selection.</summary>
    private void ShowStreams()
    {
        _rows.Clear();
        if (Current?.Item is not { Probe: { } probe } item || Container is not { } c) return;
        var picked = item.Selection(c).Select(s => s.Index).ToHashSet();
        foreach (var s in probe.Streams.OrderBy(s => s.Index)) _rows.Add(new Row(s) { Picked = picked.Contains(s.Index) });
    }

    private void Refresh()
    {
        AddButton.IsEnabled = false;
        Preview.Text = "";
        if (_engine == null || Container is not { } c) return;
        bool subtitle = RemuxRules.IsSubtitleFile(c);
        Metadata.IsEnabled = !subtitle;
        Chapters.IsEnabled = !subtitle && _files.Any(f => f.Item.Probe?.ChapterCount > 0);
        int pending = 0, ready = 0;
        foreach (var f in _files)
        {
            if (f.Item.Probe == null && f.Item.ProbeError == null) { pending++; continue; }
            var problem = f.Item.Problem(c);
            if (problem == null) ready++;
            f.State = problem ?? $"Ready: {f.Item.Selection(c).Count} of {f.Item.Probe!.Streams.Count} stream(s)"
                + (f.Item.Custom != null ? " (custom)" : "");
        }

        var folder = FolderBox.Text.Trim();
        bool folderOk = Path.IsPathFullyQualified(folder) && Directory.Exists(folder);
        if (folderOk && Current?.Item is { Probe: not null } item && item.Problem(c) == null)
        {
            var streams = item.Selection(c);
            Preview.Text = "Highlighted file: " + string.Join(", ", (subtitle ? streams : streams.Take(1).ToList())
                .Select(s => Path.GetFileName(_host.Queue.PreviewRemuxOutput(item.Source, subtitle ? s : null, c, folder))))
                + (_files.Count > 1 ? "  (same names are numbered when added)" : "");
        }

        int skipped = _files.Count - pending - ready;
        Status.Text = _files.Count == 0 ? "Add one or more media files."
            : pending > 0 ? $"Reading {pending} file(s)..."
            : !folderOk ? "Choose an existing destination folder."
            : $"{ready} file(s) ready" + (skipped > 0 ? $", {skipped} will be skipped (see Status)." : ".")
              + (Current?.Item.Problem(c) is { } why ? "\n" + why : "");
        AddButton.IsEnabled = pending == 0 && ready > 0 && folderOk;
    }

    private void SaveTicks()
    {
        if (Current is { } f) f.Item.Custom = _rows.Where(r => r.Picked).Select(r => r.Index).ToHashSet();
        Refresh();
    }

    private void FileChanged(object s, SelectionChangedEventArgs e) { ShowStreams(); Refresh(); }
    private void FormatChanged(object s, SelectionChangedEventArgs e) { ShowStreams(); Refresh(); }
    private void PickClicked(object s, RoutedEventArgs e) => SaveTicks();
    private void SelectNone(object s, RoutedEventArgs e) { foreach (var r in _rows) r.Picked = false; if (_rows.Count > 0) SaveTicks(); }
    private void ResetFile(object s, RoutedEventArgs e) { if (Current is { } f) f.Item.Custom = null; ShowStreams(); Refresh(); }
    private void ResetAll(object s, RoutedEventArgs e) { foreach (var f in _files) f.Item.Custom = null; ShowStreams(); Refresh(); }
    private void OptionClicked(object s, RoutedEventArgs e) => Refresh();
    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();

    private void RemoveFiles(object s, RoutedEventArgs e)
    {
        foreach (var f in Files.SelectedItems.Cast<FileRow>().ToList()) _files.Remove(f);
        if (Current == null && _files.Count > 0) Files.SelectedItem = _files[0];
        ShowStreams();
        Refresh();
    }

    private async void SelectFiles(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = "Media files|*.mp4;*.mkv;*.mov;*.webm;*.ts;*.m2ts;*.m4v;*.avi;*.m4a;*.mka;*.srt;*.ass;*.vtt|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try { await AddSourcesAsync(d.FileNames); }
        catch (Exception ex) { Status.Text = "The files could not be added: " + ex.Message; }
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void AddJobs(object s, RoutedEventArgs e)
    {
        if (Container is not { } c) return;
        var (added, rejected) = _host.Queue.AddRemuxBatch(_files.Select(f => f.Item).ToList(), c, FolderBox.Text.Trim(),
            Metadata.IsChecked == true, Chapters.IsChecked == true);
        if (rejected.Count > 0)
        {
            var lines = rejected.Take(12).Select(r => $"{Path.GetFileName(r.Source)}: {r.Reason}");
            MessageBox.Show(this, $"Added {added} job(s). Not added {rejected.Count}:\n\n{string.Join('\n', lines)}{(rejected.Count > 12 ? "\n..." : "")}", "Remux / Export");
        }
        if (added > 0) DialogResult = true;
    }
}
