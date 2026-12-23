using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Changes the chapters of several files. Rules live in <see cref="ChapterBatchItem"/>; saving is one queue job per file.</summary>
public partial class ChapterBatchWindow : Window
{
    private sealed class FileRow(string file) : ObservableObject
    {
        public ChapterBatchItem Item { get; } = new(file);
        public string Name => Path.GetFileName(Item.Source);
        public string Format => Path.GetExtension(Item.Source).TrimStart('.').ToUpperInvariant();
        public string? JobId { get; set; }
        private string _state = "Waiting", _operation = "", _duration = "?", _chapters = "?";
        public string State { get => _state; set => SetProperty(ref _state, value); }
        public string Operation { get => _operation; set => SetProperty(ref _operation, value); }
        public string Duration { get => _duration; set => SetProperty(ref _duration, value); }
        public string Chapters { get => _chapters; set => SetProperty(ref _chapters, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<FileRow> _files = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private IReadOnlyList<MediaChapter>? _shared;
    private FileRow? _shown;                  // the file in the right-hand panel
    private IReadOnlyList<MediaChapter> _list = Array.Empty<MediaChapter>();
    private string _shownTitle = "", _shownStart = "", _shownEnd = "";
    private int _index = -1;
    private bool _filling;

    public ChapterBatchWindow(ConversionHost host, string? current)
    {
        _filling = true;
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(760, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _files;
        // The combo orders match ChapterBatchOperation.
        CommonMode.ItemsSource = new[] { "Keep original", "Replace with shared template", "Remove all chapters" };
        CommonMode.SelectedIndex = 0;
        FileMode.ItemsSource = new[] { "Use batch operation", "Keep original", "Use shared template", "Remove all chapters", "Edit individually", "Use own imported file" };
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
                AddButton.IsEnabled = true;
                if (_initial != null && File.Exists(_initial) && ChapterEditRules.FormatFor(_initial) != null) await AddSourcesAsync(new[] { _initial });
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private ChapterBatchOperation Common => (ChapterBatchOperation)Math.Max(0, CommonMode.SelectedIndex);
    private FileRow? Selected => Files.SelectedItems.Count == 1 ? Files.SelectedItem as FileRow : null;
    private bool Busy(FileRow row) => row.JobId != null && _host.Queue.Find(row.JobId)?.Status is QueueStatus.Queued or QueueStatus.Running;
    private bool Typing => _index >= 0 && (TitleBox.Text != _shownTitle || StartBox.Text != _shownStart || EndBox.Text != _shownEnd);

    private static string Label(ChapterBatchOperation o) => o switch
    {
        ChapterBatchOperation.Replace => "Shared template",
        ChapterBatchOperation.Remove => "Remove all",
        ChapterBatchOperation.Edit => "Edited",
        ChapterBatchOperation.Import => "Own import",
        _ => "Keep original",
    };

    /// <summary>Shows what each file would get. A file with a job keeps showing that job's progress or result.</summary>
    private void Refresh()
    {
        if (SaveButton == null) return;
        int ready = 0;
        foreach (var row in _files)
        {
            if (row.JobId != null) continue;
            var plan = row.Item.Plan(Common, _shared);
            row.Operation = Label(plan.Operation);
            if (row.Item.Probe == null && row.Item.ProbeError == null && row.Item.Format != null) continue;
            if (plan.Wanted != null) ready++;
            row.State = plan.Problem ?? (plan.Wanted != null ? "Ready"
                : plan.Operation == ChapterBatchOperation.Keep ? "Keeping original" : "No change needed");
        }
        var folder = FolderBox.Text.Trim();
        bool folderOk = Directory.Exists(folder) && Path.IsPathFullyQualified(folder);
        SaveButton.IsEnabled = folderOk && (ready > 0 || Typing);
        Status.Text = _files.Count == 0 ? "Add the media files to change."
            : !folderOk ? "Choose an existing destination folder."
            : $"{ready} of {_files.Count} file(s) ready to save.";
        ShowProblem();
        if (ready == 0) Update();
    }

    private void ShowProblem() => FileProblem.Text = _shown is { } row && (row.Item.Probe != null || row.Item.ProbeError != null || row.Item.Format == null)
        ? row.Item.Plan(Common, _shared).Problem ?? "" : "";

    /// <summary>New choices replace the earlier results of files that are not being saved right now.</summary>
    private void Changed(IEnumerable<FileRow> rows)
    {
        foreach (var row in rows.Where(r => !Busy(r))) row.JobId = null;
        Refresh();
    }

    // ---- selected file ----

    private void ShowFile()
    {
        _shown = Selected;
        var item = _shown?.Item;
        FileHint.Text = _shown?.Name ?? "Select one file in the list to see and edit its chapters.";
        _filling = true;
        FileMode.SelectedIndex = item?.Override is { } own ? 1 + (int)own : 0;
        _filling = false;
        bool usable = item is { Probe: not null, Format: not null, DurationNs: not null } && !Busy(_shown!);
        FileMode.IsEnabled = Editor.IsEnabled = usable;
        _list = item?.Result(Common, _shared) ?? Array.Empty<MediaChapter>();
        Render(0);
        ShowProblem();
    }

    private void Render(int select)
    {
        bool was = _filling;
        _filling = true;
        List.Items.Clear();
        for (int i = 0; i < _list.Count; i++)
            List.Items.Add($"{i + 1,3}.   {ChapterEditRules.FormatTime(_list[i].StartNs)}  –  {ChapterEditRules.FormatTime(_list[i].EndNs)}     {_list[i].Title}");
        _index = _list.Count == 0 ? -1 : Math.Clamp(select, 0, _list.Count - 1);
        List.SelectedIndex = _index;
        _filling = was;
        ShowChapter();
    }

    private void ShowChapter()
    {
        var c = _index >= 0 ? _list[_index] : null;
        // The "shown" values are set first, so filling the boxes is not mistaken for typing.
        _shownTitle = c?.Title ?? "";
        _shownStart = c == null ? "" : ChapterEditRules.FormatTime(c.StartNs);
        _shownEnd = c == null ? "" : ChapterEditRules.FormatTime(c.EndNs);
        bool was = _filling;
        _filling = true;
        TitleBox.Text = _shownTitle;
        StartBox.Text = _shownStart;
        EndBox.Text = _shownEnd;
        _filling = was;
    }

    private void Typed(object s, TextChangedEventArgs e) { if (!_filling) Refresh(); }

    /// <summary>Any change to a list makes it this file's own list; other files are not affected.</summary>
    private void Change(IReadOnlyList<MediaChapter> list, int select)
    {
        if (_shown is not { } row) return;
        row.Item.Override = ChapterBatchOperation.Edit;
        row.Item.Edited = _list = list;
        _filling = true;
        FileMode.SelectedIndex = 1 + (int)ChapterBatchOperation.Edit;
        _filling = false;
        Render(select);
        Changed(new[] { row });
    }

    /// <summary>Takes over what was typed. Untouched times keep their full precision.</summary>
    private bool Commit()
    {
        if (!Typing) return true;
        var c = _list[_index];
        long start = c.StartNs, end = c.EndNs;
        if (StartBox.Text != _shownStart && !ChapterEditRules.TryParseTime(StartBox.Text, out start)
            || EndBox.Text != _shownEnd && !ChapterEditRules.TryParseTime(EndBox.Text, out end))
        { Status.Text = "Enter times as HH:MM:SS.mmm, MM:SS or seconds."; return false; }
        var edited = new MediaChapter(start, end, TitleBox.Text);
        var changed = _list.ToList();
        changed[_index] = edited;
        var sorted = changed.OrderBy(x => x.StartNs).ToList();
        Change(sorted, sorted.IndexOf(edited));
        return true;
    }

    private void Apply(object s, RoutedEventArgs e) => Commit();

    private void ChapterSelected(object s, SelectionChangedEventArgs e)
    {
        if (_filling || List.SelectedIndex == _index) return;
        var wanted = List.SelectedIndex;
        var before = _list;
        var item = wanted >= 0 && wanted < _list.Count ? _list[wanted] : null;
        if (!Commit()) { _filling = true; List.SelectedIndex = _index; _filling = false; return; }
        if (ReferenceEquals(before, _list)) { _index = wanted; ShowChapter(); return; }
        Render(item == null ? wanted : Math.Max(0, _list.ToList().IndexOf(item)));
    }

    private void FileChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling || ReferenceEquals(Selected, _shown)) return;
        if (_shown != null && _files.Contains(_shown) && !Commit())
        {
            // Stay on the file until the typed times are fixed, so they are not lost.
            _filling = true;
            Files.SelectedItem = _shown;
            _filling = false;
            return;
        }
        ShowFile();
    }

    private void FileModeChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling || _shown is not { } row) return;
        var chosen = FileMode.SelectedIndex <= 0 ? (ChapterBatchOperation?)null : (ChapterBatchOperation)(FileMode.SelectedIndex - 1);
        if (!Commit())
        {
            // Keep the typed text so it can be corrected.
            _filling = true;
            FileMode.SelectedIndex = row.Item.Override is { } own ? 1 + (int)own : 0;
            _filling = false;
            return;
        }
        // Editing starts from the file's own chapters and keeps earlier edits.
        if (chosen == ChapterBatchOperation.Edit) row.Item.Edited ??= row.Item.Original;
        row.Item.Override = chosen;
        Changed(new[] { row });
        ShowFile();
        if (chosen == ChapterBatchOperation.Import && row.Item.Imported == null) ImportOwn(s, e);
    }

    private void AddChapter(object s, RoutedEventArgs e)
    {
        if (_shown is not { } row || !Commit()) return;
        if (!ChapterEditRules.TryParseTime(AddBox.Text, out var at)) { Status.Text = "Enter the new chapter time as HH:MM:SS.mmm."; return; }
        var (list, index, error) = ChapterEditRules.Add(_list, at, row.Item.DurationNs);
        if (error != null) Status.Text = error; else Change(list, index);
    }

    private void RemoveChapter(object s, RoutedEventArgs e)
    {
        if (_index >= 0 && _shown?.Item.Format is { } format) Change(ChapterEditRules.Remove(_list, _index, ChapterEditRules.NeedsContiguous(format)), _index);
    }

    private void MoveEarlier(object s, RoutedEventArgs e) => MoveBy(-1);
    private void MoveLater(object s, RoutedEventArgs e) => MoveBy(1);
    private void MoveBy(int direction)
    {
        if (!Commit() || _index < 0) return;
        if (_list.Count < 2) { Status.Text = "Move swaps two chapters, so add a second chapter first."; return; }
        if (_index + direction < 0 || _index + direction >= _list.Count) { Status.Text = direction < 0 ? "This chapter is already first." : "This chapter is already last."; return; }
        Change(ChapterEditRules.Move(_list, _index, direction), _index + direction);
    }

    private void CloseGaps(object s, RoutedEventArgs e)
    {
        if (_shown?.Item is not { Format: { } format } item || !Commit() || _list.Count == 0) return;
        Change(ChapterEditRules.CloseGaps(_list, ChapterEditRules.NeedsContiguous(format) ? item.DurationNs : null), _index);
    }

    // ---- import and export ----

    private IReadOnlyList<MediaChapter>? PickTemplate()
    {
        var d = new OpenFileDialog { Filter = "FFmetadata|*.txt;*.ffmeta;*.ffmetadata|All files|*.*" };
        if (d.ShowDialog(this) != true) return null;
        var (chapters, error) = ChapterBatchItem.Read(d.FileName);
        if (error != null) Status.Text = "Not imported. " + error;
        return chapters;
    }

    private void ImportShared(object s, RoutedEventArgs e)
    {
        if (!Commit() || PickTemplate() is not { } chapters) return;
        _shared = chapters;
        SharedInfo.Text = $"Template: {chapters.Count} chapter(s)";
        // Importing a template is a clear wish to use it.
        _filling = true;
        CommonMode.SelectedIndex = (int)ChapterBatchOperation.Replace;
        _filling = false;
        Changed(_files.Where(r => (r.Item.Override ?? Common) == ChapterBatchOperation.Replace));
        ShowFile();
    }

    private void ImportOwn(object s, RoutedEventArgs e)
    {
        if (_shown is not { } row || !Commit() || PickTemplate() is not { } chapters) return;
        row.Item.Imported = chapters;
        row.Item.Override = ChapterBatchOperation.Import;
        Changed(new[] { row });
        ShowFile();
    }

    private void Export(object s, RoutedEventArgs e)
    {
        if (_shown is not { } row || !Commit()) return;
        if (_list.Count == 0 || ChapterEditRules.Validate(_list, row.Item.DurationNs) != null) { Status.Text = "Add valid chapters before exporting."; return; }
        var d = new SaveFileDialog { Filter = "FFmetadata|*.ffmeta|Text|*.txt", FileName = Path.GetFileNameWithoutExtension(row.Item.Source) + "_chapters" };
        if (d.ShowDialog(this) != true) return;
        // Never write over a media file in the list.
        if (_files.Any(f => BookmarkRules.SamePath(d.FileName, f.Item.Source))) { Status.Text = "Choose a different file name."; return; }
        try { File.WriteAllText(d.FileName, ChapterEditRules.Export(_list)); Status.Text = "Chapters exported."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Not exported. " + ex.Message; }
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
                        row.Duration = row.Item.DurationNs is { } d ? ChapterEditRules.FormatTime(d) : "Unknown";
                        row.Chapters = row.Item.Original.Count.ToString();
                    }
                }
                finally { _reading.Release(); }
                if (ReferenceEquals(row, _shown)) ShowFile();
                if (!Typing) Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    private void CommonModeChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        // Keep anything typed for the selected file before the lists are redrawn.
        Commit();
        Changed(_files.Where(r => r.Item.Override == null));
        if (!Typing) ShowFile();       // times that could not be read stay for correction
    }

    // ---- saving ----

    private void Save(object s, RoutedEventArgs e)
    {
        if (!Commit()) return;
        var rows = _files.Where(r => r.JobId == null).ToList();
        var (added, rejected) = _host.Queue.AddChapterBatch(rows.Select(r => r.Item).ToList(), Common, _shared, FolderBox.Text.Trim());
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
        if (_shown is { JobId: not null, Item.DurationNs: not null } shown && !Busy(shown)) FileMode.IsEnabled = Editor.IsEnabled = true;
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
        var patterns = string.Join(';', ChapterEditRules.Formats.Select(f => "*" + f.Extension));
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
