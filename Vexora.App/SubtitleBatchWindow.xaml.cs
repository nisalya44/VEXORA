using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Changes the subtitle tracks of several files. Rules live in <see cref="SubtitleBatchItem"/>; saving is one queue job per file.</summary>
public partial class SubtitleBatchWindow : Window
{
    private sealed class FileRow(string file) : ObservableObject
    {
        public SubtitleBatchItem Item { get; } = new(file);
        public string Name => Path.GetFileName(Item.Source);
        public string Format => Path.GetExtension(Item.Source).TrimStart('.').ToUpperInvariant();
        public string? JobId { get; set; }
        private string _state = "Waiting", _operation = "", _duration = "?", _tracks = "?";
        public string State { get => _state; set => SetProperty(ref _state, value); }
        public string Operation { get => _operation; set => SetProperty(ref _operation, value); }
        public string Duration { get => _duration; set => SetProperty(ref _duration, value); }
        public string Tracks { get => _tracks; set => SetProperty(ref _tracks, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<FileRow> _files = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private ExternalSubtitle? _sharedFile;
    private FileRow? _shown;                  // the file in the right-hand panel
    private List<SubtitleDraft> _rows = new();
    private bool _filling;

    public SubtitleBatchWindow(ConversionHost host, string? current)
    {
        _filling = true;
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(760, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _files;
        // The first three match SubtitleBatchOperation; the file list adds one entry for "follow".
        CommonMode.ItemsSource = new[] { "Keep original", "Add shared subtitle", "Remove all subtitles" };
        CommonMode.SelectedIndex = 0;
        FileMode.ItemsSource = new[] { "Follow batch operation", "Keep original", "Use shared subtitle", "Remove all subtitles", "Add own subtitle file", "Edit tracks individually" };
        _filling = false;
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
                AddButton.IsEnabled = SharedButton.IsEnabled = true;
                if (_initial != null && File.Exists(_initial) && SubtitleRules.FormatFor(_initial) != null) await AddSourcesAsync(new[] { _initial });
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private SubtitleBatchOperation Common => (SubtitleBatchOperation)Math.Max(0, CommonMode.SelectedIndex);
    private ExternalSubtitle? Shared => _sharedFile == null ? null : _sharedFile with
    {
        Title = SharedTitle.Text, Language = SharedLanguage.Text.Trim().ToLowerInvariant(),
        Default = SharedDefault.IsChecked == true, Forced = SharedForced.IsChecked == true,
    };
    private FileRow? Selected => Files.SelectedItems.Count == 1 ? Files.SelectedItem as FileRow : null;
    private bool Busy(FileRow row) => row.JobId != null && _host.Queue.Find(row.JobId)?.Status is QueueStatus.Queued or QueueStatus.Running;
    private SubtitleDraft? Track => List.SelectedIndex >= 0 && List.SelectedIndex < _rows.Count ? _rows[List.SelectedIndex] : null;

    private static string Label(SubtitleBatchOperation o) => o switch
    {
        SubtitleBatchOperation.AddShared => "Shared subtitle",
        SubtitleBatchOperation.RemoveAll => "Remove all",
        SubtitleBatchOperation.Import => "Own subtitle",
        SubtitleBatchOperation.Edit => "Edited",
        _ => "Keep original",
    };

    /// <summary>Shows what each file would get. A file with a job keeps showing that job's progress or result.</summary>
    private void Refresh()
    {
        if (SaveButton == null) return;
        int ready = 0;
        var shared = Shared;
        foreach (var row in _files)
        {
            if (row.JobId != null) continue;
            var plan = row.Item.Plan(Common, shared);
            row.Operation = Label(plan.Operation);
            if (row.Item.Probe == null && row.Item.ProbeError == null && row.Item.Format != null) continue;
            if (plan.Edit != null) ready++;
            row.State = plan.Problem ?? (plan.Edit != null ? "Ready: " + string.Join(", ", SubtitleRules.Summary(row.Item.Probe!, plan.Edit))
                : plan.Operation == SubtitleBatchOperation.Keep ? "Keeping original" : "No change needed");
        }
        var folder = FolderBox.Text.Trim();
        bool folderOk = Directory.Exists(folder) && Path.IsPathFullyQualified(folder);
        SaveButton.IsEnabled = folderOk && ready > 0;
        Status.Text = _files.Count == 0 ? "Add the media files to change."
            : !folderOk ? "Choose an existing destination folder."
            : $"{ready} of {_files.Count} file(s) ready to save.";
        ShowProblem();
        if (ready == 0) Update();
    }

    private void ShowProblem() => FileProblem.Text = _shown is { } row && (row.Item.Probe != null || row.Item.ProbeError != null || row.Item.Format == null)
        ? row.Item.Plan(Common, Shared).Problem ?? "" : "";

    /// <summary>New choices replace the earlier results of files that are not being saved right now.</summary>
    private void Changed(IEnumerable<FileRow> rows)
    {
        foreach (var row in rows.ToList().Where(r => !Busy(r))) row.JobId = null;
        Refresh();
    }

    // ---- selected file and its tracks ----

    private void ShowFile()
    {
        _shown = Selected;
        var item = _shown?.Item;
        FileHint.Text = _shown?.Name ?? "Select one file in the list to see and edit its subtitle tracks.";
        _filling = true;
        FileMode.SelectedIndex = item?.Override is { } own ? 1 + (int)own : 0;
        _filling = false;
        bool usable = item is { Probe: not null, Format: not null } && !Busy(_shown!);
        FileMode.IsEnabled = Editor.IsEnabled = usable;
        _rows = item?.Probe == null ? new() : item.Drafts(item.Wanted(Common, Shared)).ToList();
        Render(0);
        ShowProblem();
    }

    private string Describe(SubtitleDraft r)
    {
        var item = _shown!.Item;
        var added = item.Wanted(Common, Shared).Add;
        var codec = r.Stream?.Codec ?? added?.Codec ?? "?";
        var head = r.Stream == null ? $"NEW: {Path.GetFileName(added?.Path)}" : $"Stream {r.Stream.Index}";
        var other = r.Stream?.Dispositions.Where(d => d is not ("default" or "forced")).ToList();
        var flags = (r.Default ? "  •  DEFAULT" : "") + (r.Forced ? "  •  FORCED" : "")
            + (other is { Count: > 0 } ? "  •  " + string.Join(", ", other).Replace('_', ' ') : "");
        var fits = item.Format is { } f && SubtitleRules.WhyNot(f, codec, r.Stream?.Index ?? SubtitleRules.NewIndex) != null ? "  •  CANNOT be copied" : "";
        var line = $"{head}  •  {codec}  •  {(r.Language.Length == 0 ? "und" : r.Language)}  •  {(r.Title.Length == 0 ? "(no title)" : r.Title)}{flags}{fits}";
        return r.Remove ? "✖ REMOVE   " + line : line;
    }

    private void Render(int select)
    {
        bool was = _filling;
        _filling = true;
        List.Items.Clear();
        foreach (var r in _rows) List.Items.Add(Describe(r));
        List.SelectedIndex = _rows.Count == 0 ? -1 : Math.Clamp(select, 0, _rows.Count - 1);
        _filling = was;
        ShowTrack();
    }

    private void ShowTrack()
    {
        bool was = _filling;
        _filling = true;
        var r = Track;
        var format = _shown?.Item.Format;
        TitleBox.Text = r?.Title ?? "";
        LanguageBox.Text = r?.Language ?? "";
        DefaultBox.IsChecked = r?.Default == true;
        ForcedBox.IsChecked = r?.Forced == true;
        RemoveBox.IsChecked = r?.Remove == true;
        LanguageBox.IsEnabled = DefaultBox.IsEnabled = RemoveBox.IsEnabled = r != null;
        TitleBox.IsEnabled = r != null && format != null && SubtitleRules.CanStoreTitle(format);
        ForcedBox.IsEnabled = r != null && format != null && (SubtitleRules.CanStoreForced(format) || r.Forced);
        _filling = was;
    }

    private void TrackSelected(object s, SelectionChangedEventArgs e) { if (!_filling) ShowTrack(); }

    /// <summary>Any track change makes it this file's own edit; other files are not affected.</summary>
    private void Edited(object s, RoutedEventArgs e)
    {
        if (_filling || _shown is not { } row || Track is not { } track) return;
        var item = row.Item;
        var file = item.Wanted(Common, Shared).Add;
        int at = List.SelectedIndex;
        bool isDefault = DefaultBox.IsChecked == true;
        // One default at a time: ticking it here unticks it everywhere else.
        if (isDefault && !track.Default) _rows = _rows.Select(r => r with { Default = false }).ToList();
        _rows[at] = _rows[at] with
        {
            Title = TitleBox.Text, Language = LanguageBox.Text.Trim().ToLowerInvariant(),
            Default = isDefault, Forced = ForcedBox.IsChecked == true, Remove = RemoveBox.IsChecked == true,
        };
        bool dropped = _rows[at] is { Stream: null, Remove: true };
        if (dropped) _rows.RemoveAt(at);
        item.Edited = item.FromDrafts(_rows, file);
        item.Override = SubtitleBatchOperation.Edit;
        _filling = true;
        FileMode.SelectedIndex = 1 + (int)SubtitleBatchOperation.Edit;
        // Only the list text changes, so typing keeps its cursor.
        if (dropped) Render(0);
        else
        {
            for (int i = 0; i < _rows.Count; i++) List.Items[i] = Describe(_rows[i]);
            List.SelectedIndex = at;
        }
        _filling = false;
        Changed(new[] { row });
    }

    private void FileChanged(object s, SelectionChangedEventArgs e)
    {
        if (!_filling && !ReferenceEquals(Selected, _shown)) ShowFile();
    }

    private void FileModeChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling || _shown is not { } row) return;
        var chosen = FileMode.SelectedIndex <= 0 ? (SubtitleBatchOperation?)null : (SubtitleBatchOperation)(FileMode.SelectedIndex - 1);
        row.Item.Override = chosen;
        Changed(new[] { row });
        ShowFile();
        if (chosen == SubtitleBatchOperation.Import && row.Item.Own == null) ImportOwn(s, e);
    }

    // ---- subtitle files ----

    private async Task<ExternalSubtitle?> PickSubtitleAsync()
    {
        if (_engine == null) return null;
        var d = new OpenFileDialog { Filter = "Subtitles|*.srt;*.ass;*.ssa;*.vtt" };
        if (d.ShowDialog(this) != true) return null;
        try
        {
            var engine = _engine;
            var file = d.FileName;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (subtitle, error) = await Task.Run(() => SubtitleRules.InspectAsync(engine, file, limit.Token), limit.Token);
            if (error != null) Status.Text = "Not added. " + error;
            return subtitle;
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the subtitle took too long."; }
        catch (Exception ex) { Status.Text = "Not added. " + ex.Message; }
        return null;
    }

    private async void ImportShared(object s, RoutedEventArgs e)
    {
        if (await PickSubtitleAsync() is not { } file) return;
        _sharedFile = file;
        SharedInfo.Text = $"{Path.GetFileName(file.Path)} ({file.Codec})";
        // Choosing a shared file is a clear wish to use it.
        _filling = true;
        CommonMode.SelectedIndex = (int)SubtitleBatchOperation.AddShared;
        _filling = false;
        Changed(_files.Where(r => (r.Item.Override ?? Common) == SubtitleBatchOperation.AddShared));
        ShowFile();
    }

    private async void ImportOwn(object s, RoutedEventArgs e)
    {
        if (_shown is not { } row || await PickSubtitleAsync() is not { } file) return;
        if (!_files.Contains(row) || Busy(row)) return;
        var item = row.Item;
        if (item.Override == SubtitleBatchOperation.Edit && item.Edited is { } edit)
        {
            // Keep the other track changes and put this file in as the one new track.
            item.Edited = edit with { Add = file };
        }
        else
        {
            item.Own = file;
            item.Override = SubtitleBatchOperation.Import;
        }
        Changed(new[] { row });
        ShowFile();
    }

    private void SharedTyped(object s, RoutedEventArgs e)
    {
        if (_filling) return;
        Changed(_files.Where(r => (r.Item.Override ?? Common) == SubtitleBatchOperation.AddShared));
        if (_shown is { Item.Override: not SubtitleBatchOperation.Edit }) ShowFile();
    }

    private void CommonModeChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        Changed(_files.Where(r => r.Item.Override == null));
        ShowFile();
    }

    // ---- files ----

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
                    else
                    {
                        row.Duration = row.Item.Probe.Seconds is { } d ? TimeSpan.FromSeconds(d).ToString(@"hh\:mm\:ss") : "Unknown";
                        row.Tracks = row.Item.TrackCount.ToString();
                    }
                }
                finally { _reading.Release(); }
                if (ReferenceEquals(row, _shown)) ShowFile();
                Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---- saving ----

    private void Save(object s, RoutedEventArgs e)
    {
        var rows = _files.Where(r => r.JobId == null).ToList();
        var shared = Shared;
        var removing = rows.Count(r => r.Item.Plan(Common, shared).Edit is { Remove.Count: > 0 });
        if (removing > 0 && MessageBox.Show(this,
                $"Subtitle tracks will be removed from {removing} new copy(ies). The Status column lists the streams.\n\nOriginal files are not changed. Continue?",
                "Remove subtitle tracks", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var (added, rejected) = _host.Queue.AddSubtitleBatch(rows.Select(r => r.Item).ToList(), Common, shared, FolderBox.Text.Trim());
        foreach (var job in added)
            if (rows.FirstOrDefault(r => r.Item.Source == job.Source) is { } row) { row.JobId = job.Id; row.State = "Queued"; }
        foreach (var (source, reason) in rejected)
            if (rows.FirstOrDefault(r => r.Item.Source == source) is { } row) row.State = "Not saved: " + reason;
        SaveButton.IsEnabled = false;       // change something to save again
        _host.Queue.RunJobs(added.Select(j => j.Id));
        ShowFile();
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
        // A finished job unlocks its file for further editing.
        if (_shown is { JobId: not null, Item.Probe: not null } shown && !Busy(shown)) FileMode.IsEnabled = Editor.IsEnabled = true;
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

    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();

    private void RemoveFiles(object s, RoutedEventArgs e)
    {
        // Only the list changes; files on disk and queued jobs stay.
        _filling = true;
        foreach (var row in Files.SelectedItems.Cast<FileRow>().ToList()) _files.Remove(row);
        _filling = false;
        ShowFile();
        Refresh();
    }

    private async void SelectFiles(object s, RoutedEventArgs e)
    {
        var patterns = string.Join(';', SubtitleRules.Formats.Select(f => "*" + f.Extension));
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
