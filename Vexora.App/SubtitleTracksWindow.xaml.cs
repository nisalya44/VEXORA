using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Add, remove and edit the embedded subtitle tracks of one local file. Rules live in <see cref="SubtitleRules"/>; saving is a queue job.</summary>
public partial class SubtitleTracksWindow : Window
{
    private sealed class Row
    {
        public MediaStreamInfo? Stream;       // null for the file being added
        public string Title = "", Language = "";
        public bool Default, Forced, Remove;
    }

    private readonly ConversionHost _host;
    private readonly CancellationTokenSource _closed = new();
    private readonly List<Row> _rows = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private ConversionPreset? _format;
    private ExternalSubtitle? _added;
    private string? _source, _jobId;
    private bool _loading, _rendering;

    public SubtitleTracksWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        Height = Math.Min(720, SystemParameters.WorkArea.Height);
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
                else Status.Text = "Open a media file to see its subtitle tracks.";
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private Row? Chosen => List.SelectedIndex >= 0 && List.SelectedIndex < _rows.Count ? _rows[List.SelectedIndex] : null;

    private async Task LoadFileAsync(string path)
    {
        if (_engine == null || _loading) return;
        _loading = true;
        OpenButton.IsEnabled = false;
        try
        {
            _probe = null; _jobId = null; _added = null; _rows.Clear();
            Render(-1);
            Tools.IsEnabled = false;
            _source = Path.GetFullPath(path);
            SourceBox.Text = _source;
            FolderBox.Text = Path.GetDirectoryName(_source) ?? "";
            Bar.Value = 0;
            _format = SubtitleRules.FormatFor(_source);
            if (_format == null) { Status.Text = "Subtitle tracks cannot be edited in this file type. Supported: " + SubtitleRules.Supported + "."; return; }
            Status.Text = "Reading...";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var engine = _engine;
            var file = _source;
            var probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
            if (probe == null) { Status.Text = "The file could not be read as media."; return; }
            if (MetadataRules.WhyNot(_format, probe) is { } blocked) { Status.Text = blocked; return; }
            _probe = probe;
            Fill();
            Tools.IsEnabled = true;
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the file took too long."; }
        catch (Exception ex) { Status.Text = "The file could not be read: " + ex.Message; }
        finally { _loading = false; OpenButton.IsEnabled = true; Refresh(); }
    }

    private void Fill()
    {
        _rows.Clear();
        _added = null;
        foreach (var s in _probe!.Streams.Where(s => s.Type == MediaStreamType.Subtitle).OrderBy(s => s.Index))
            _rows.Add(new Row { Stream = s, Title = s.Title ?? "", Language = s.Language ?? "", Default = s.IsDefault, Forced = s.IsForced });
        Render(0);
        Report();
    }

    private string Describe(Row r)
    {
        var flags = (r.Default ? "  •  DEFAULT" : "") + (r.Forced ? "  •  FORCED" : "");
        var other = r.Stream?.Dispositions.Where(d => d is not ("default" or "forced")).ToList();
        if (other is { Count: > 0 }) flags += "  •  " + string.Join(", ", other).Replace('_', ' ');
        var codec = r.Stream?.Codec ?? _added!.Codec;
        var fits = SubtitleRules.WhyNot(_format!, codec, r.Stream?.Index ?? SubtitleRules.NewIndex) == null ? "can be copied" : "CANNOT be copied into this container";
        var head = r.Stream == null ? $"NEW: {Path.GetFileName(_added!.Path)}" : $"Stream {r.Stream.Index}";
        var line = $"{head}  •  {codec}  •  {(r.Language.Length == 0 ? "und" : r.Language)}  •  {(r.Title.Length == 0 ? "(no title)" : r.Title)}{flags}  •  {fits}";
        return r.Remove ? "✖ WILL BE REMOVED   " + line : line;
    }

    private void Render(int select)
    {
        _rendering = true;
        List.Items.Clear();
        foreach (var r in _rows) List.Items.Add(Describe(r));
        List.SelectedIndex = _rows.Count == 0 ? -1 : Math.Clamp(select, 0, _rows.Count - 1);
        _rendering = false;
        ShowSelected();
    }

    private void ShowSelected()
    {
        _rendering = true;
        var r = Chosen;
        Editor.IsEnabled = r != null;
        TitleBox.Text = r?.Title ?? "";
        LanguageBox.Text = r?.Language ?? "";
        DefaultBox.IsChecked = r?.Default == true;
        ForcedBox.IsChecked = r?.Forced == true;
        RemoveBox.IsChecked = r?.Remove == true;
        TitleBox.IsEnabled = _format != null && SubtitleRules.CanStoreTitle(_format);
        ForcedBox.IsEnabled = _format != null && (SubtitleRules.CanStoreForced(_format) || r?.Forced == true);
        _rendering = false;
    }

    private void Selected(object s, SelectionChangedEventArgs e) { if (!_rendering) ShowSelected(); }

    private void Edited(object s, RoutedEventArgs e)
    {
        if (_rendering || Chosen is not { } r) return;
        r.Title = TitleBox.Text;
        r.Language = LanguageBox.Text.Trim().ToLowerInvariant();
        r.Forced = ForcedBox.IsChecked == true;
        bool isDefault = DefaultBox.IsChecked == true;
        // One default at a time: ticking it here unticks it everywhere else.
        if (isDefault && !r.Default) foreach (var other in _rows) other.Default = false;
        r.Default = isDefault;
        r.Remove = RemoveBox.IsChecked == true;
        if (r.Remove && r.Stream == null) { _rows.Remove(r); _added = null; Render(0); }
        else
        {
            // Only the list text changes, so typing keeps its cursor.
            _rendering = true;
            int at = List.SelectedIndex;
            for (int i = 0; i < _rows.Count; i++) List.Items[i] = Describe(_rows[i]);
            List.SelectedIndex = at;
            _rendering = false;
        }
        Report();
    }

    private SubtitleEdit Edit()
    {
        var added = _rows.FirstOrDefault(r => r.Stream == null);
        return SubtitleRules.Build(_probe!, _rows.Where(r => r.Remove && r.Stream != null).Select(r => r.Stream!.Index),
            _rows.Where(r => r.Stream != null).Select(r => new SubtitleTrackChange(r.Stream!.Index, r.Language, r.Title, r.Default, r.Forced)),
            added == null ? null : _added! with { Language = added.Language, Title = added.Title, Default = added.Default, Forced = added.Forced });
    }

    private string? Problem(SubtitleEdit edit) => SubtitleRules.Plan(_format!, new RemuxSettings
    {
        Streams = MetadataRules.Streams(_format!, _probe!).Select(RemuxStreamPick.From).ToArray(), Subtitles = edit,
    }, _probe!).Error;

    private void Report()
    {
        if (_probe == null) return;
        var edit = Edit();
        var summary = SubtitleRules.Summary(_probe, edit);
        Status.Text = summary.Count == 0
            ? _rows.Count == 0 ? "This file has no subtitle tracks. Add a subtitle file to embed one." : "Select a track to edit it, or add a subtitle file."
            : (Problem(edit) is { } problem ? "⚠ " + problem + "\n" : "") + string.Join("\n", summary);
    }

    private async void AddFile(object s, RoutedEventArgs e)
    {
        if (_engine == null || _probe == null || _loading) return;
        var d = new OpenFileDialog { Filter = "Subtitles|*.srt;*.ass;*.ssa;*.vtt" };
        if (d.ShowDialog(this) != true) return;
        _loading = true;
        try
        {
            var engine = _engine;
            var file = d.FileName;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (added, error) = await Task.Run(() => SubtitleRules.InspectAsync(engine, file, limit.Token), limit.Token);
            if (added == null) { Status.Text = "Not added. " + error; return; }
            if (SubtitleRules.WhyNot(_format!, added.Codec) is { } no) { Status.Text = "Not added. " + no; return; }
            _added = added;
            _rows.RemoveAll(r => r.Stream == null);      // one new file at a time
            _rows.Add(new Row());
            Render(_rows.Count - 1);
            Report();
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the subtitle took too long."; }
        catch (Exception ex) { Status.Text = "Not added. " + ex.Message; }
        finally { _loading = false; Refresh(); }
    }

    private void RemoveAll(object s, RoutedEventArgs e)
    {
        _rows.RemoveAll(r => r.Stream == null);
        _added = null;
        foreach (var r in _rows) r.Remove = true;
        Render(0);
        Report();
    }

    private void Reset(object s, RoutedEventArgs e) { if (_probe != null) Fill(); }

    private bool Running => _jobId != null && _host.Queue.Find(_jobId)?.Status is QueueStatus.Queued or QueueStatus.Running;
    private void Refresh() => SaveButton.IsEnabled = !_loading && _probe != null && !Running;

    private void Save(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null || _loading) return;
        var edit = Edit();
        if (edit.Remove.Count > 0 && MessageBox.Show(this,
                "These tracks will not be in the new copy:\n\n" + string.Join("\n", SubtitleRules.Summary(_probe, edit).Where(x => x.StartsWith("REMOVE")))
                + "\n\nThe original file is not changed. Continue?", "Remove subtitle tracks", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var (job, error) = _host.Queue.AddSubtitles(_source, _probe, edit, FolderBox.Text.Trim());
        if (job == null) { Status.Text = error ?? "The subtitle tracks could not be saved."; return; }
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
        var patterns = string.Join(';', SubtitleRules.Formats.Select(f => "*" + f.Extension));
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
