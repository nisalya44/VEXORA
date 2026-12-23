using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Edit the chapters of one local file. Rules live in <see cref="ChapterEditRules"/>; saving is a queue job.</summary>
public partial class ChapterEditorWindow : Window
{
    private readonly ConversionHost _host;
    private readonly Func<string, long, bool> _jump;
    private readonly CancellationTokenSource _closed = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private ConversionPreset? _format;
    private IReadOnlyList<MediaChapter> _list = Array.Empty<MediaChapter>();
    private string? _source, _jobId;
    private string _shownTitle = "", _shownStart = "", _shownEnd = "";
    private int _index = -1;
    private bool _loading, _rendering;

    public ChapterEditorWindow(ConversionHost host, string? current, Func<string, long, bool> jump)
    {
        InitializeComponent();
        _host = host;
        _jump = jump;
        Height = Math.Min(720, SystemParameters.WorkArea.Height);
        Tools.IsEnabled = false;
        _host.Queue.Changed += OnChanged;
        _host.Queue.Progressed += OnProgressed;
        Closed += (_, _) => { _closed.Cancel(); _host.Queue.Changed -= OnChanged; _host.Queue.Progressed -= OnProgressed; };
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, _) = await _host.LoadAsync();
                _engine = engine;
                if (engine == null) { Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save."; OpenButton.IsEnabled = false; }
                else if (current != null && File.Exists(current)) await LoadFileAsync(current);
                else Status.Text = "Open a media file to see its chapters.";
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private long? Duration => _probe == null ? null : ChapterEditRules.DurationNs(_probe);

    private async Task LoadFileAsync(string path)
    {
        if (_engine == null || _loading) return;
        _loading = true;
        OpenButton.IsEnabled = false;
        try
        {
            _probe = null; _jobId = null; _list = Array.Empty<MediaChapter>();
            Render(-1);
            Tools.IsEnabled = false;
            _source = Path.GetFullPath(path);
            SourceBox.Text = _source;
            FolderBox.Text = Path.GetDirectoryName(_source) ?? "";
            DurationText.Text = "";
            Bar.Value = 0;
            _format = ChapterEditRules.FormatFor(_source);
            if (_format == null) { Status.Text = "Chapters cannot be edited in this file type. Supported: " + ChapterEditRules.Supported + "."; return; }
            Status.Text = "Reading...";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var engine = _engine;
            var file = _source;
            var probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
            if (probe == null) { Status.Text = "The file could not be read as media."; return; }
            if (ChapterEditRules.DurationNs(probe) is not { } length) { Status.Text = "The duration of this file is unknown, so chapters cannot be edited."; return; }
            if (MetadataRules.WhyNot(_format, probe) is { } blocked) { Status.Text = blocked; return; }
            _probe = probe;
            _list = probe.Chapters.ToList();
            DurationText.Text = $"Duration {ChapterEditRules.FormatTime(length)}";
            Tools.IsEnabled = true;
            Render(0);
            Status.Text = ChapterEditRules.Validate(_list, length, _format) is { } problem ? "Existing chapters need fixing. " + problem
                : _list.Count == 0 ? "No chapters yet. Enter a time and choose Add at time." : "Edit chapters, then Save copy.";
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the file took too long."; }
        catch (Exception ex) { Status.Text = "The file could not be read: " + ex.Message; }
        finally { _loading = false; OpenButton.IsEnabled = true; Refresh(); }
    }

    private void Render(int select)
    {
        _rendering = true;
        List.Items.Clear();
        for (int i = 0; i < _list.Count; i++)
            List.Items.Add($"{i + 1,3}.   {ChapterEditRules.FormatTime(_list[i].StartNs)}  –  {ChapterEditRules.FormatTime(_list[i].EndNs)}     {_list[i].Title}");
        _index = _list.Count == 0 ? -1 : Math.Clamp(select, 0, _list.Count - 1);
        List.SelectedIndex = _index;
        _rendering = false;
        ShowSelected();
    }

    private void ShowSelected()
    {
        var c = _index >= 0 ? _list[_index] : null;
        TitleBox.Text = _shownTitle = c?.Title ?? "";
        StartBox.Text = _shownStart = c == null ? "" : ChapterEditRules.FormatTime(c.StartNs);
        EndBox.Text = _shownEnd = c == null ? "" : ChapterEditRules.FormatTime(c.EndNs);
    }

    private void Selected(object s, SelectionChangedEventArgs e)
    {
        if (_rendering || List.SelectedIndex == _index) return;
        var wanted = List.SelectedIndex;
        var before = _list;
        var item = wanted >= 0 && wanted < _list.Count ? _list[wanted] : null;
        if (!Commit()) { _rendering = true; List.SelectedIndex = _index; _rendering = false; return; }
        // Nothing typed: just show the new one. Otherwise committing may have re-sorted the list.
        if (ReferenceEquals(before, _list)) { _index = wanted; ShowSelected(); return; }
        Render(item == null ? wanted : Math.Max(0, _list.ToList().IndexOf(item)));
    }

    /// <summary>Takes over what was typed. Untouched times keep their full precision.</summary>
    private bool Commit()
    {
        if (_index < 0 || TitleBox.Text == _shownTitle && StartBox.Text == _shownStart && EndBox.Text == _shownEnd) return true;
        var c = _list[_index];
        long start = c.StartNs, end = c.EndNs;
        if (StartBox.Text != _shownStart && !ChapterEditRules.TryParseTime(StartBox.Text, out start)
            || EndBox.Text != _shownEnd && !ChapterEditRules.TryParseTime(EndBox.Text, out end))
        { Status.Text = "Enter times as HH:MM:SS.mmm, MM:SS or seconds."; return false; }
        var edited = new MediaChapter(start, end, TitleBox.Text);
        var changed = _list.ToList();
        changed[_index] = edited;
        _list = changed.OrderBy(x => x.StartNs).ToList();
        Render(_list.ToList().IndexOf(edited));
        Report();
        return true;
    }

    private void Report() => Status.Text = _format != null && ChapterEditRules.Validate(_list, Duration, _format) is { } problem
        ? problem : "Changes are not saved yet. Choose Save copy when done.";

    private void Change(IReadOnlyList<MediaChapter> list, int select) { _list = list; Render(select); Report(); }

    private void Apply(object s, RoutedEventArgs e) => Commit();

    private void AddChapter(object s, RoutedEventArgs e)
    {
        if (!Commit()) return;
        if (!ChapterEditRules.TryParseTime(AddBox.Text, out var at)) { Status.Text = "Enter the new chapter time as HH:MM:SS.mmm."; return; }
        var (list, index, error) = ChapterEditRules.Add(_list, at, Duration);
        if (error != null) Status.Text = error; else Change(list, index);
    }

    private void RemoveChapter(object s, RoutedEventArgs e)
    {
        if (_index >= 0 && _format != null) Change(ChapterEditRules.Remove(_list, _index, ChapterEditRules.NeedsContiguous(_format)), _index);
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

    private void CloseGaps(object s, RoutedEventArgs e) { if (Commit()) Change(ChapterEditRules.CloseGaps(_list, _format != null && ChapterEditRules.NeedsContiguous(_format) ? Duration : null), _index); }

    private void JumpTo(object s, RoutedEventArgs e)
    {
        if (!Commit() || _index < 0 || _source == null) return;
        Status.Text = _jump(_source, _list[_index].StartNs / ChapterEditRules.Ms)
            ? "Player moved to the chapter start." : "Play this file in VEXORA first, then jump.";
    }

    private void Import(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "FFmetadata|*.txt;*.ffmeta;*.ffmetadata|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try
        {
            if (new FileInfo(d.FileName).Length > 1024 * 1024) { Status.Text = "That file is too large for a chapter list."; return; }
            var (chapters, error) = ChapterEditRules.Parse(File.ReadAllText(d.FileName));
            error ??= ChapterEditRules.Validate(chapters!, Duration);
            if (error != null) Status.Text = "Not imported. " + error; else Change(chapters!, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Not imported. " + ex.Message; }
    }

    private void Export(object s, RoutedEventArgs e)
    {
        if (!Commit()) return;
        if (_list.Count == 0 || ChapterEditRules.Validate(_list, Duration) != null) { Status.Text = "Add valid chapters before exporting."; return; }
        var d = new SaveFileDialog { Filter = "FFmetadata|*.ffmeta|Text|*.txt", FileName = Path.GetFileNameWithoutExtension(_source) + "_chapters" };
        if (d.ShowDialog(this) != true) return;
        // Never write over the media file being edited.
        if (BookmarkRules.SamePath(d.FileName, _source)) { Status.Text = "Choose a different file name."; return; }
        try { File.WriteAllText(d.FileName, ChapterEditRules.Export(_list)); Status.Text = "Chapters exported."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = "Not exported. " + ex.Message; }
    }

    private bool Running => _jobId != null && _host.Queue.Find(_jobId)?.Status is QueueStatus.Queued or QueueStatus.Running;
    private void Refresh() => SaveButton.IsEnabled = !_loading && _probe != null && !Running;

    private void Save(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null || !Commit()) return;
        if (ChapterEditRules.Named(_list).SequenceEqual(ChapterEditRules.Named(_probe.Chapters))) { Status.Text = "Nothing has changed."; return; }
        var (job, error) = _host.Queue.AddChapters(_source, _probe, _list, FolderBox.Text.Trim());
        if (job == null) { Status.Text = error ?? "The chapters could not be saved."; return; }
        _jobId = job.Id;
        Bar.Value = 0;
        _host.Queue.RunJob(job.Id);
        Update();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(new Action(Update));
    private void OnProgressed(string id, ConversionProgress p) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (id == _jobId && Running) Bar.Value = p.Percent ?? Bar.Value;
    }));

    private void Update()
    {
        if (_jobId != null && _host.Queue.Find(_jobId) is { } job)
        {
            Bar.Value = job.Status == QueueStatus.Completed ? 100 : Bar.Value;
            Status.Text = job.Status switch
            {
                QueueStatus.Queued => _host.Queue.Notice.Length > 0 ? _host.Queue.Notice : "Waiting for the queue...",
                QueueStatus.Running => "Saving...",
                QueueStatus.Completed => $"✓ Saved {Path.GetFileName(job.Output)}\n{job.Message}",
                _ => $"Not saved. {job.Message}",
            };
        }
        Refresh();
    }

    private async void SelectFile(object s, RoutedEventArgs e)
    {
        var patterns = string.Join(';', ChapterEditRules.Formats.Select(f => "*" + f.Extension));
        var d = new OpenFileDialog { Filter = $"Media files|{patterns}|All files|*.*" };
        if (d.ShowDialog(this) == true) await LoadFileAsync(d.FileName);
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void ShowQueue(object s, RoutedEventArgs e) => DialogResult = true;
}
