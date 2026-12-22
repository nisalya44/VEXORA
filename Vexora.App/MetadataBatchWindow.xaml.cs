using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Edit common tags of several files. Rules live in <see cref="MetadataBatchItem"/>; saving is one queue job per file.</summary>
public partial class MetadataBatchWindow : Window
{
    private sealed class FileRow(string file) : ObservableObject
    {
        public MetadataBatchItem Item { get; } = new(file);
        public string Name => Path.GetFileName(Item.Source);
        public string? JobId { get; set; }
        private string _state = "Waiting";
        public string State { get => _state; set => SetProperty(ref _state, value); }
        private Dictionary<string, string> _values = MetadataRules.Fields.ToDictionary(f => f.Key, _ => "");
        public Dictionary<string, string> Values { get => _values; private set => SetProperty(ref _values, value); }
        public void ShowValues()
        {
            var now = Item.Current;
            Values = MetadataRules.Fields.ToDictionary(f => f.Key, f => now.GetValueOrDefault(f.Key, "").Replace('\n', ' '));
        }
    }

    // Choice order in the combo boxes. A file has one extra first choice: use the batch value.
    private const int Keep = 0, Set = 1, Clear = 2;
    private sealed record Editor(ComboBox Mode, TextBox Box);

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<FileRow> _files = new();
    private readonly Dictionary<string, Editor> _common = new(), _own = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private bool _filling;

    public MetadataBatchWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(720, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _files;
        BuildEditors(CommonPanel, _common, new[] { "Keep", "Set", "Clear" }, CommonEdited);
        BuildEditors(FilePanel, _own, new[] { "Use batch", "Keep original", "Set", "Clear" }, FileEdited);
        ShowFile();
        _host.Queue.Changed += OnChanged;
        _host.Queue.Progressed += OnProgressed;
        Closed += (_, _) => { _closed.Cancel(); _host.Queue.Changed -= OnChanged; _host.Queue.Progressed -= OnProgressed; };
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, _) = await _host.LoadAsync();
                _engine = engine;
                if (engine == null) { Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save."; return; }
                AddButton.IsEnabled = true;
                if (_initial != null && File.Exists(_initial) && MetadataRules.FormatFor(_initial) != null) await AddSourcesAsync(new[] { _initial });
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private void BuildEditors(StackPanel panel, Dictionary<string, Editor> editors, string[] choices, Action<string> edited)
    {
        foreach (var field in MetadataRules.Fields)
        {
            panel.Children.Add(new TextBlock { Text = field.Label, Margin = new Thickness(0, 8, 0, 2) });
            var line = new DockPanel();
            var mode = new ComboBox { Width = 130, ItemsSource = choices, SelectedIndex = 0, VerticalAlignment = VerticalAlignment.Top };
            var box = new TextBox { Margin = new Thickness(6, 0, 0, 0) };
            if (field.Key == "comment") { box.AcceptsReturn = true; box.TextWrapping = TextWrapping.Wrap; box.MinHeight = 56; }
            DockPanel.SetDock(mode, Dock.Left);
            line.Children.Add(mode);
            line.Children.Add(box);
            panel.Children.Add(line);
            var key = field.Key;
            int set = choices.Length - 2;       // "Set" is always second to last
            // Typing picks "Set", so there is no extra click.
            box.TextChanged += (_, _) => { if (_filling) return; if (box.Text.Length > 0) mode.SelectedIndex = set; edited(key); };
            mode.SelectionChanged += (_, _) => { if (!_filling) edited(key); };
            editors[key] = new(mode, box);
        }
    }

    private Dictionary<string, string> CommonValues()
    {
        var values = new Dictionary<string, string>();
        foreach (var (key, e) in _common)
            if (e.Mode.SelectedIndex == Clear) values[key] = "";
            else if (e.Mode.SelectedIndex == Set && e.Box.Text.Length > 0) values[key] = e.Box.Text;
        return values;
    }

    private void CommonEdited(string key)
    {
        // New choices replace earlier results.
        foreach (var row in _files.Where(r => !Busy(r))) row.JobId = null;
        Refresh();
    }

    private void FileEdited(string key)
    {
        if (Files.SelectedItems.Count != 1 || Files.SelectedItem is not FileRow row) return;
        var e = _own[key];
        int mode = e.Mode.SelectedIndex - 1;     // -1 is "Use batch"
        if (mode == Keep) row.Item.Overrides[key] = null;
        else if (mode == Clear) row.Item.Overrides[key] = "";
        else if (mode == Set && e.Box.Text.Length > 0) row.Item.Overrides[key] = e.Box.Text;
        else row.Item.Overrides.Remove(key);
        if (!Busy(row)) row.JobId = null;
        Refresh();
    }

    /// <summary>Fills the "Selected file" tab from the one highlighted file.</summary>
    private void ShowFile()
    {
        var row = Files.SelectedItems.Count == 1 ? Files.SelectedItem as FileRow : null;
        var format = row?.Item.Format;
        var now = row?.Item.Current;
        FileHint.Text = row == null ? "Select one file in the list to give it its own values." : row.Name;
        _filling = true;
        foreach (var (key, e) in _own)
        {
            string? why = format == null ? null : MetadataRules.WhyUnsupported(format, key);
            bool enabled = row?.Item.Probe != null && why == null;
            e.Mode.IsEnabled = e.Box.IsEnabled = enabled;
            bool has = row != null && row.Item.Overrides.TryGetValue(key, out _);
            var value = has ? row!.Item.Overrides[key] : null;
            e.Mode.SelectedIndex = !has ? 0 : 1 + (value == null ? Keep : value.Length == 0 ? Clear : Set);
            e.Box.Text = value ?? "";
            e.Box.ToolTip = why ?? (now != null && now.TryGetValue(key, out var old) && old.Length > 0 ? "Now: " + old : "Now: (empty)");
            ToolTipService.SetShowOnDisabled(e.Box, true);
        }
        _filling = false;
    }

    private bool Busy(FileRow row) => row.JobId != null && _host.Queue.Find(row.JobId)?.Status is QueueStatus.Queued or QueueStatus.Running;

    /// <summary>Shows what each file would get. A file with a job keeps showing that job's progress or result.</summary>
    private void Refresh()
    {
        if (SaveButton == null) return;
        var common = CommonValues();
        int ready = 0;
        foreach (var row in _files)
        {
            if (row.JobId != null) continue;
            if (row.Item.Probe == null && row.Item.ProbeError == null && row.Item.Format != null) continue;
            var plan = row.Item.Plan(common);
            if (plan.Problem == null) ready++;
            row.State = (plan.Problem ?? $"Ready: {plan.Edits.Count} change(s)")
                + (plan.Skipped.Count > 0 ? $" (skipped, not supported: {string.Join(", ", plan.Skipped)})" : "");
        }
        bool folderOk = Directory.Exists(FolderBox.Text.Trim()) && Path.IsPathFullyQualified(FolderBox.Text.Trim());
        SaveButton.IsEnabled = ready > 0 && folderOk;
        Status.Text = _files.Count == 0 ? "Add the media files to edit."
            : !folderOk ? "Choose an existing destination folder."
            : $"{ready} of {_files.Count} file(s) ready to save.";
        if (ready == 0) Update();
    }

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
        if (Files.SelectedItem == null) Files.SelectedItem = added[0];
        Refresh();
        var engine = _engine;
        try
        {
            foreach (var row in added)
            {
                await _reading.WaitAsync(_closed.Token);       // one ffprobe at a time
                try
                {
                    if (!_files.Contains(row) || row.Item.Format == null) continue;
                    row.State = "Reading...";
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    try { row.Item.Probe = await Task.Run(() => engine.ProbeAsync(row.Item.Source, limit.Token), limit.Token); }
                    catch (Exception) when (!_closed.IsCancellationRequested) { }
                    if (row.Item.Probe == null) row.Item.ProbeError = "Could not be read as media.";
                    row.ShowValues();
                }
                finally { _reading.Release(); }
                if (ReferenceEquals(row, Files.SelectedItem)) ShowFile();
                Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Save(object s, RoutedEventArgs e)
    {
        var rows = _files.Where(r => r.JobId == null).ToList();
        var (added, rejected) = _host.Queue.AddMetadataBatch(rows.Select(r => r.Item).ToList(), CommonValues(), FolderBox.Text.Trim());
        foreach (var job in added)
            if (rows.FirstOrDefault(r => r.Item.Source == job.Source) is { } row) { row.JobId = job.Id; row.State = "Queued"; }
        foreach (var (source, reason) in rejected)
            if (rows.FirstOrDefault(r => r.Item.Source == source) is { } row) row.State = "Not saved: " + reason;
        SaveButton.IsEnabled = false;       // change something to save again
        _host.Queue.RunJobs(added.Select(j => j.Id));
        Update();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(new Action(Update));
    private void OnProgressed(string id, ConversionProgress p) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_files.FirstOrDefault(r => r.JobId == id) is { } row && _host.Queue.Find(id)?.Status == QueueStatus.Running)
            row.State = p.Percent is { } pc ? $"{p.State} {pc:0}%" : $"{p.State}...";
    }));

    private void Update()
    {
        int total = 0, done = 0, failed = 0;
        foreach (var row in _files)
        {
            if (row.JobId == null) continue;
            total++;
            if (_host.Queue.Find(row.JobId) is not { } job) { done++; continue; }     // finished and trimmed from history
            switch (job.Status)
            {
                case QueueStatus.Queued: row.State = "Queued"; break;
                case QueueStatus.Running: break;
                case QueueStatus.Completed: done++; row.State = $"✓ Saved {Path.GetFileName(job.Output)}. {job.Message}"; break;
                default: failed++; row.State = "✗ " + job.Message; break;
            }
        }
        if (total == 0) return;
        Bar.Value = (done + failed) * 100.0 / total;
        Status.Text = _host.Queue.Notice.Length > 0 ? _host.Queue.Notice
            : $"{done} saved, {failed} failed, {total - done - failed} remaining.";
    }

    private void FileChanged(object s, SelectionChangedEventArgs e) => ShowFile();
    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();

    private void RemoveFiles(object s, RoutedEventArgs e)
    {
        // Only the list changes; files on disk and queued jobs stay.
        foreach (var row in Files.SelectedItems.Cast<FileRow>().ToList()) _files.Remove(row);
        ShowFile();
        Refresh();
    }

    private async void SelectFiles(object s, RoutedEventArgs e)
    {
        var patterns = string.Join(';', MetadataRules.Formats.Select(f => "*" + f.Extension));
        var d = new OpenFileDialog { Multiselect = true, Filter = $"Media files|{patterns}|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try { await AddSourcesAsync(d.FileNames); }
        catch (Exception ex) { Status.Text = "The files could not be added: " + ex.Message; }
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    // The jobs keep running; the main window opens the queue once this dialog has closed.
    private void ShowQueue(object s, RoutedEventArgs e) => DialogResult = true;
}
