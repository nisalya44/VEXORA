using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
namespace Vexora.App;

/// <summary>A view of the application's queue. Closing it changes nothing about the jobs.</summary>
public partial class ConversionQueueWindow : Window
{
    private sealed class Row(ConversionJob job, int? position) : ObservableObject
    {
        public ConversionJob Job { get; } = job;
        public string Position => position?.ToString() ?? "";
        public string Source => Path.GetFileName(Job.Source);
        public string Output => Path.GetFileName(Job.Output);
        public string Format => Job.PresetId.ToUpperInvariant() + (Job.Encoding is { } e ? " · " + e.Name : "")
            + (Job.Remux?.Clip is { } c ? $" · clip {ClipRules.Format(c.Start)} – {ClipRules.Format(c.End)}" : "")
            + (Job.Remux?.Subtitles is { } subs ? $" · subtitles: {(subs.Add != null ? 1 : 0)} added, {subs.Changes.Count} edited, {subs.Remove.Count} removed" : "")
            + (Job.Remux?.TagEdits is { } tags ? $" · {tags.Count} metadata change(s)" : "")
            + (Job.Remux?.Artwork is { } art ? $" · artwork: {art.Action.ToString().ToLowerInvariant()}" : "")
            + (Job.Remux is { } x ? x.FrameAccurate ? $" · FRAME-ACCURATE re-encode, {x.Streams.Count} stream(s), {ExactClipRules.AudioName(x.AudioCodec)} audio" : $" · copy {x.Streams.Count} stream(s)" : "")
            + (Job.Audio?.Track is { } t ? $" · stream {t.Index}" + (t.Language is { } l ? $" ({l})" : "") : "");
        public string Size => Job.SizeBytes > 0 ? $"{Job.SizeBytes / 1048576.0:N1} MB" : "";
        public string Message => Job.Message;
        public bool IsRunning => Job.Status == QueueStatus.Running;
        public bool IsHistory => Job.Status is QueueStatus.Completed or QueueStatus.Cancelled;
        private string? _status;
        public string Status { get => _status ?? Job.Status.ToString(); set => SetProperty(ref _status, value); }
    }

    private readonly ConversionHost _host;
    private ConversionQueueService Queue => _host.Queue;
    private List<Row> _rows = new();

    public ConversionQueueWindow(ConversionHost host)
    {
        InitializeComponent();
        _host = host;
        Queue.Changed += OnChanged;
        Queue.Progressed += OnProgressed;
        Closed += (_, _) => { Queue.Changed -= OnChanged; Queue.Progressed -= OnProgressed; };
        Reload();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(new Action(Reload));
    private void OnProgressed(string id, ConversionProgress p) => Dispatcher.BeginInvoke(new Action(() => Show(id, p)));

    private List<Row> Selected => Jobs.SelectedItems.Cast<Row>().ToList();
    private IEnumerable<string> SelectedIds => Selected.Select(r => r.Job.Id);

    private void Reload()
    {
        var selected = SelectedIds.ToHashSet();
        var jobs = Queue.Jobs;
        int n = 0;
        _rows = jobs.Select(j => new Row(j, j.Status == QueueStatus.Queued ? ++n : null)).ToList();
        Jobs.ItemsSource = _rows;
        foreach (var r in _rows.Where(r => selected.Contains(r.Job.Id))) Jobs.SelectedItems.Add(r);

        var active = jobs.FirstOrDefault(j => j.Status == QueueStatus.Running);
        if (active == null) { Bar.IsIndeterminate = false; Bar.Value = 0; }
        var counts = $"{n} pending, {jobs.Count(j => j.Status == QueueStatus.Completed)} completed, {jobs.Count(j => j.Status is QueueStatus.Failed or QueueStatus.Interrupted)} need attention.";
        if (Queue.Notice.Length > 0) Status.Text = Queue.Notice;
        else if (active == null) Status.Text = counts;
        StartButton.IsEnabled = n > 0 && !Queue.IsStarted;
        PauseButton.IsEnabled = Queue.IsStarted;
        CancelButton.IsEnabled = active != null;
        ClearButton.IsEnabled = _rows.Any(r => r.IsHistory);
        UpdateButtons();
    }

    private void Show(string id, ConversionProgress p)
    {
        var row = _rows.FirstOrDefault(r => r.Job.Id == id);
        if (row == null || Queue.Find(id)?.Status != QueueStatus.Running) return;   // late report
        var text = p.State.ToString();
        if (p.Percent is { } pc) text += $"  {pc:0}%";
        row.Status = text;
        Bar.IsIndeterminate = p.Percent == null;
        Bar.Value = p.Percent ?? 0;
        if (p.ProcessedSeconds > 0) text += $"  •  {TimeSpan.FromSeconds(p.ProcessedSeconds):hh\\:mm\\:ss} processed";
        if (p.Speed is { } sp) text += $"  •  {sp:0.##}x";
        if (p.Eta is { } eta) text += $"  •  about {eta:hh\\:mm\\:ss} left";
        Status.Text = $"{row.Source}: {text}";
    }

    private void UpdateButtons()
    {
        var s = Selected;
        bool pending = s.Any(r => r.Job.Status == QueueStatus.Queued);
        UpButton.IsEnabled = DownButton.IsEnabled = s.Count == 1 && pending;
        SkipButton.IsEnabled = pending;
        RetryButton.IsEnabled = s.Any(r => r.Job.Status is QueueStatus.Failed or QueueStatus.Interrupted or QueueStatus.Cancelled);
        RemoveButton.IsEnabled = s.Any(r => !r.IsRunning);
        Detail.Text = s.Count == 1 ? $"{s[0].Job.Source}  →  {s[0].Job.Output}\n{s[0].Message}" : "";
    }

    private void SelectionChanged(object s, SelectionChangedEventArgs e) => UpdateButtons();
    private void AddFiles(object s, RoutedEventArgs e) => new BatchAddWindow(_host) { Owner = this }.ShowDialog();
    private void StartQueue(object s, RoutedEventArgs e) => Queue.Start();
    private void PauseQueue(object s, RoutedEventArgs e) => Queue.Pause();
    private void CancelCurrent(object s, RoutedEventArgs e) => Queue.CancelActive();
    private void ClearCompleted(object s, RoutedEventArgs e) => Queue.ClearCompleted();
    private void MoveUp(object s, RoutedEventArgs e) { if (Selected is [var r]) Queue.Move(r.Job.Id, -1); }
    private void MoveDown(object s, RoutedEventArgs e) { if (Selected is [var r]) Queue.Move(r.Job.Id, 1); }
    private void CancelSelected(object s, RoutedEventArgs e) => Queue.CancelPending(SelectedIds.ToList());
    private void Retry(object s, RoutedEventArgs e) => Queue.Retry(SelectedIds.ToList());
    private void Remove(object s, RoutedEventArgs e) => Queue.Remove(SelectedIds.ToList());
}
