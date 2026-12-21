using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Dialogs and display only; every conversion rule lives in <see cref="ConversionService"/>.</summary>
public partial class ConvertWindow : Window
{
    private readonly ConversionHost _host;
    private readonly Action _openQueue;
    private IConversionEngine? _engine;
    private IReadOnlyList<ConversionPreset> _available = Array.Empty<ConversionPreset>();
    private SourceProbe? _probe;
    private CancellationTokenSource? _probeCts;
    private string? _jobId;
    private string? _finished;
    private readonly EncodingPanel _encoding;

    public ConvertWindow(ConversionHost host, Action openQueue, string? source)
    {
        InitializeComponent();
        _host = host;
        _openQueue = openQueue;
        EncodingHost.Content = _encoding = new EncodingPanel(host);
        MaxHeight = SystemParameters.WorkArea.Height;
        // Scroll rather than run off screen when Advanced settings is open.
        var body = (UIElement)Content;
        Content = null;
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };
        _host.Queue.Changed += QueueChanged;
        _host.Queue.Progressed += QueueProgressed;
        Closed += (_, _) => { _host.Queue.Changed -= QueueChanged; _host.Queue.Progressed -= QueueProgressed; };
        Loaded += async (_, _) =>
        {
            await LoadEngineAsync();
            if (source != null && File.Exists(source)) await SetSourceAsync(source);
        };
    }

    private bool Busy => _jobId != null;

    private async Task LoadEngineAsync()
    {
        try
        {
            var (engine, location, presets) = await _host.LoadAsync();
            _engine = engine;
            _available = presets;
            Status.Text = _engine == null
                ? "FFmpeg was not found. Install it (winget install Gyan.FFmpeg) and reopen VEXORA, or use Locate FFmpeg."
                : "Ready. Using " + location;
        }
        catch (Exception ex) { _engine = null; _available = Array.Empty<ConversionPreset>(); Status.Text = "FFmpeg could not be used: " + ex.Message; }
        ShowPresets();
    }

    private async Task SetSourceAsync(string path)
    {
        _probeCts?.Cancel();
        var cts = _probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        SourceBox.Text = path;
        _probe = null;
        SourceInfo.Text = "Reading...";
        ShowPresets();
        if (string.IsNullOrWhiteSpace(FolderBox.Text)) FolderBox.Text = Path.GetDirectoryName(path) ?? "";
        NameBox.Text = Path.GetFileNameWithoutExtension(path) + "_converted";
        SourceProbe? probe = null;
        try { if (_engine != null) probe = await _engine.ProbeAsync(path, cts.Token); }
        catch (Exception) { /* reported below as unreadable */ }
        if (cts != _probeCts) return;                 // a newer file was chosen meanwhile
        _probe = probe;
        long bytes = FileDetails.Read(path).SizeBytes ?? 0;
        SourceInfo.Text = _engine == null ? "Source details need FFmpeg."
            : probe == null ? "This file could not be read as media."
            : $"{probe.Summary}  •  {bytes / 1048576.0:N1} MB";
        ShowPresets();
    }

    private void ShowPresets()
    {
        var keep = (Presets.SelectedItem as ConversionPreset)?.Id;
        var list = _probe == null ? _available : _available.Where(p => ConversionPresets.Fits(p, _probe)).ToList();
        Presets.ItemsSource = list;
        Presets.SelectedItem = list.FirstOrDefault(p => p.Id == keep) ?? list.FirstOrDefault();
        _encoding.SetPreset(Presets.SelectedItem as ConversionPreset);
        UpdateDestination();
    }

    private string? OutputPath()
    {
        if (Presets.SelectedItem is not ConversionPreset p || FolderBox.Text.Trim().Length == 0 || NameBox.Text.Trim().Length == 0) return null;
        var name = NameBox.Text.Trim();
        // A separator in the name would silently change the folder.
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return Path.Combine(FolderBox.Text.Trim(), name + p.Extension);
    }

    private void UpdateDestination()
    {
        var output = OutputPath();
        Destination.Text = output == null ? "Enter a valid folder and file name." : "Saves to: " + output;
        StartButton.IsEnabled = !Busy && _engine != null && _probe != null && output != null;
        QueueButton.IsEnabled = StartButton.IsEnabled;
    }

    private void PresetChanged(object s, SelectionChangedEventArgs e)
    {
        _encoding?.SetPreset(Presets.SelectedItem as ConversionPreset);
        UpdateDestination();
    }
    private void OutputChanged(object s, TextChangedEventArgs e) => UpdateDestination();

    private async void BrowseSource(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Media files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.wmv;*.flv;*.ts;*.m4v;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (d.ShowDialog(this) == true) await SetSourceAsync(d.FileName);
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private async void LocateEngine(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "Select ffmpeg.exe (ffprobe.exe must be beside it)", Filter = "ffmpeg.exe|ffmpeg.exe" };
        if (d.ShowDialog(this) != true) return;
        var folder = Path.GetDirectoryName(d.FileName)!;
        if (FfmpegEngine.Find(new[] { folder }, searchPath: false) == null) { Status.Text = "ffprobe.exe was not found beside that file."; return; }
        try { _host.SaveLocation(folder); }
        catch (Exception ex) { Status.Text = "Could not remember that location: " + ex.Message; return; }
        await LoadEngineAsync();
        if (SourceBox.Text.Length > 0) await SetSourceAsync(SourceBox.Text);
    }

    private void Start(object s, RoutedEventArgs e) => Submit(runNow: true);
    private void AddToQueue(object s, RoutedEventArgs e) => Submit(runNow: false);
    private void OpenQueue(object s, RoutedEventArgs e) => _openQueue();

    private void ExtractAudio(object s, RoutedEventArgs e)
    {
        var files = SourceBox.Text.Length > 0 ? new[] { SourceBox.Text } : Array.Empty<string>();
        if (new AudioExtractWindow(_host, files) { Owner = this }.ShowDialog() == true) _openQueue();
    }

    private void AddSeveral(object s, RoutedEventArgs e)
    {
        if (new BatchAddWindow(_host) { Owner = this }.ShowDialog() == true) _openQueue();
    }

    private void Submit(bool runNow)
    {
        if (Busy || _engine == null || Presets.SelectedItem is not ConversionPreset preset || OutputPath() is not { } output) return;
        if (!_encoding.TryGet(out var encoding, out var problem)) { Status.Text = problem; return; }
        var request = new ConversionRequest(SourceBox.Text, output, preset) { Encoding = encoding };
        if (File.Exists(output) && !ConversionRules.SameFile(request.Source, output))
        {
            if (MessageBox.Show(this, $"{Path.GetFileName(output)} already exists. Replace it?", "Convert / Save",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            request = request with { Overwrite = true };
        }

        var (job, error) = _host.Queue.Add(request);
        if (job == null) { Status.Text = error; return; }
        _finished = null;
        FolderButton.Visibility = Visibility.Collapsed;
        if (!runNow)
        {
            Status.Text = "Added to the conversion queue." + (request.Overwrite ? " Permission to replace the file ends when VEXORA closes." : "");
            return;
        }
        _jobId = job.Id;
        SetRunning(true);
        Status.Text = _host.Queue.IsBusy ? "Waiting for the active conversion to finish..." : "Preparing";
        _host.Queue.RunJob(job.Id);
    }

    // Queue events arrive on background threads; post them, never wait, so shutdown cannot deadlock.
    private void QueueChanged() => Dispatcher.BeginInvoke(new Action(RefreshJob));
    private void QueueProgressed(string id, ConversionProgress p) =>
        Dispatcher.BeginInvoke(new Action(() => { if (id == _jobId) ShowProgress(p); }));

    private void RefreshJob()
    {
        if (_jobId == null) return;
        var job = _host.Queue.Find(_jobId);
        bool waiting = job?.Status is QueueStatus.Queued or QueueStatus.Running;
        if (waiting && _host.Queue.Notice.Length == 0) return;
        _jobId = null;
        SetRunning(false);
        UpdateDestination();
        Bar.IsIndeterminate = false;
        Bar.Value = job?.Status == QueueStatus.Completed ? 100 : 0;
        Status.Text = waiting ? _host.Queue.Notice : job?.Message ?? "The job was removed from the queue.";
        _finished = job?.Status == QueueStatus.Completed ? job.Output : null;
        FolderButton.Visibility = _finished == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetRunning(bool running)
    {
        Setup.IsEnabled = !running;
        EngineButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        StartButton.IsEnabled = !running;
        QueueButton.IsEnabled = !running;
        if (running) { FolderButton.Visibility = Visibility.Collapsed; Bar.Value = 0; }
    }

    private void ShowProgress(ConversionProgress p)
    {
        if (_jobId == null) return;   // late report: the final message wins
        Bar.IsIndeterminate = p.Percent == null;
        Bar.Value = p.Percent ?? 0;
        var text = p.State.ToString();
        if (p.State == ConversionState.Converting)
        {
            if (p.Percent is { } pc) text += $"  {pc:0}%";
            else if (p.ProcessedSeconds > 0) text += $"  {TimeSpan.FromSeconds(p.ProcessedSeconds):hh\\:mm\\:ss} processed";
            if (p.Speed is { } sp) text += $"  •  {sp:0.##}x";
            if (p.Eta is { } eta) text += $"  •  about {eta:hh\\:mm\\:ss} left";
        }
        Status.Text = text;
    }

    private void CancelConversion(object s, RoutedEventArgs e) { CancelButton.IsEnabled = false; if (_jobId != null) _host.Queue.Cancel(_jobId); }

    private void OpenOutputFolder(object s, RoutedEventArgs e)
    {
        if (_finished == null) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_finished}\"") { UseShellExecute = false }); }
        catch (Exception ex) { Status.Text = "Could not open File Explorer: " + ex.Message; }
    }

    // Closing this window leaves the job with the queue, which outlives it.
    protected override void OnClosing(CancelEventArgs e)
    {
        _probeCts?.Cancel();
        base.OnClosing(e);
    }
}
