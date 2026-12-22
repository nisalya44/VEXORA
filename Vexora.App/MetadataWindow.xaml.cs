using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Edit common tags of one local file. Rules live in <see cref="MetadataRules"/>; saving is a queue job.</summary>
public partial class MetadataWindow : Window
{
    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly Dictionary<string, TextBox> _boxes = new();
    private readonly CancellationTokenSource _closed = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private IReadOnlyDictionary<string, string> _current = new Dictionary<string, string>();
    private string? _source, _jobId;
    private bool _loading;

    public MetadataWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(720, SystemParameters.WorkArea.Height);
        foreach (var f in MetadataRules.Fields)
        {
            FieldsPanel.Children.Add(new TextBlock { Text = f.Label, Margin = new Thickness(0, 6, 0, 2) });
            var box = new TextBox { IsEnabled = false };
            if (f.Key == "comment") { box.AcceptsReturn = true; box.TextWrapping = TextWrapping.Wrap; box.MinHeight = 56; }
            box.TextChanged += Edited;
            _boxes[f.Key] = box;
            FieldsPanel.Children.Add(box);
        }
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
                else if (_initial != null && File.Exists(_initial)) await LoadFileAsync(_initial);
                else Status.Text = "Open a media file to see its metadata.";
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private async Task LoadFileAsync(string path)
    {
        if (_engine == null || _loading) return;
        _loading = true;
        OpenButton.IsEnabled = false;
        try
        {
            _probe = null;
            _jobId = null;
            _source = Path.GetFullPath(path);
            SourceBox.Text = _source;
            FolderBox.Text = Path.GetDirectoryName(_source) ?? "";
            Bar.Value = 0;
            foreach (var box in _boxes.Values) { box.Text = ""; box.IsEnabled = false; box.ToolTip = null; }
            var format = MetadataRules.FormatFor(_source);
            if (format == null)
            {
                Status.Text = "Metadata editing is not supported for this file type. Supported: "
                    + string.Join(", ", MetadataRules.Formats.Select(f => f.Extension)) + ".";
                return;
            }
            Status.Text = "Reading...";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var engine = _engine;
            var file = _source;
            var probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
            if (probe == null) { Status.Text = "The file could not be read as media."; return; }
            _current = MetadataRules.Read(probe, format.Extension);
            foreach (var (key, box) in _boxes)
            {
                var why = MetadataRules.WhyUnsupported(format, key);
                box.Text = _current[key];
                box.IsEnabled = why == null;
                box.ToolTip = why;
                ToolTipService.SetShowOnDisabled(box, true);
            }
            if (MetadataRules.WhyNot(format, probe) is { } blocked)
            {
                foreach (var box in _boxes.Values) box.IsEnabled = false;
                Status.Text = blocked;
                return;
            }
            _probe = probe;
            var missing = MetadataRules.Fields.Where(f => MetadataRules.WhyUnsupported(format, f.Key) != null).Select(f => f.Label).ToList();
            Status.Text = "Change any field, then Save copy. The original is never modified."
                + (missing.Count > 0 ? $" Not supported by this format: {string.Join(", ", missing)}." : "");
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the file took too long."; }
        catch (Exception ex) { Status.Text = "The file could not be read: " + ex.Message; }
        finally { _loading = false; OpenButton.IsEnabled = true; Refresh(); }
    }

    private Dictionary<string, string> Changes() =>
        MetadataRules.Changes(_current, _boxes.Where(b => b.Value.IsEnabled).ToDictionary(b => b.Key, b => b.Value.Text));

    private bool Running => _jobId != null && _host.Queue.Find(_jobId)?.Status is QueueStatus.Queued or QueueStatus.Running;

    private void Refresh()
    {
        if (SaveButton == null) return;
        SaveButton.IsEnabled = !_loading && _probe != null && !Running && Changes().Count > 0 && Directory.Exists(FolderBox.Text.Trim());
    }

    private void Edited(object s, TextChangedEventArgs e) => Refresh();

    private void Save(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null) return;
        var (job, error) = _host.Queue.AddMetadata(_source, _probe, Changes(), FolderBox.Text.Trim());
        if (job == null) { Status.Text = error ?? "The change could not be saved."; return; }
        _jobId = job.Id;
        Bar.Value = 0;
        _host.Queue.RunJob(job.Id);     // only this job, not everything else that is pending
        Update();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(new Action(Update));
    private void OnProgressed(string id, ConversionProgress p) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (id != _jobId || !Running) return;
        Bar.Value = p.Percent ?? Bar.Value;
        Status.Text = $"{p.State}...";
    }));

    private void Update()
    {
        if (_jobId != null && _host.Queue.Find(_jobId) is { } job)
        {
            var name = Path.GetFileName(job.Output);
            Bar.Value = job.Status == QueueStatus.Completed ? 100 : Bar.Value;
            Status.Text = job.Status switch
            {
                QueueStatus.Queued => _host.Queue.Notice.Length > 0 ? _host.Queue.Notice : "Waiting for the queue...",
                QueueStatus.Running => "Saving...",
                QueueStatus.Completed => $"✓ Saved {name}\n{job.Message}",
                _ => $"Not saved. {job.Message}",
            };
        }
        Refresh();
    }

    private async void SelectFile(object s, RoutedEventArgs e)
    {
        var patterns = string.Join(';', MetadataRules.Formats.Select(f => "*" + f.Extension));
        var d = new OpenFileDialog { Filter = $"Media files|{patterns}|All files|*.*" };
        if (d.ShowDialog(this) == true) await LoadFileAsync(d.FileName);
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    // The job keeps running; the main window opens the queue once this dialog has closed.
    private void ShowQueue(object s, RoutedEventArgs e) => DialogResult = true;
}
