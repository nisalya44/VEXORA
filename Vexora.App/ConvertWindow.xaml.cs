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
    private readonly string _enginePathFile;
    private FfmpegEngine? _engine;
    private IReadOnlyList<ConversionPreset> _available = Array.Empty<ConversionPreset>();
    private SourceProbe? _probe;
    private CancellationTokenSource? _probeCts, _runCts;
    private Task<ConversionResult>? _job;
    private string? _finished;

    public ConvertWindow(string dataDirectory, string? source)
    {
        InitializeComponent();
        _enginePathFile = Path.Combine(dataDirectory, "ffmpeg-path.txt");
        Loaded += async (_, _) =>
        {
            await LoadEngineAsync();
            if (source != null && File.Exists(source)) await SetSourceAsync(source);
        };
    }

    private bool Busy => _job is { IsCompleted: false };

    private async Task LoadEngineAsync()
    {
        try
        {
            string? saved = File.Exists(_enginePathFile) ? File.ReadAllText(_enginePathFile).Trim() : null;
            _engine = FfmpegEngine.Find(new[] { saved, Path.Combine(AppContext.BaseDirectory, "ffmpeg") });
            _available = _engine == null ? Array.Empty<ConversionPreset>()
                : ConversionPresets.Available(await _engine.GetCapabilitiesAsync(CancellationToken.None));
            Status.Text = _engine == null
                ? "FFmpeg was not found. Install it (winget install Gyan.FFmpeg) and reopen VEXORA, or use Locate FFmpeg."
                : "Ready. Using " + _engine.Location;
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
    }

    private void PresetChanged(object s, SelectionChangedEventArgs e) => UpdateDestination();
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
        try { Directory.CreateDirectory(Path.GetDirectoryName(_enginePathFile)!); File.WriteAllText(_enginePathFile, folder); }
        catch (Exception ex) { Status.Text = "Could not remember that location: " + ex.Message; return; }
        await LoadEngineAsync();
        if (SourceBox.Text.Length > 0) await SetSourceAsync(SourceBox.Text);
    }

    private async void Start(object s, RoutedEventArgs e)
    {
        if (Busy || _engine == null || Presets.SelectedItem is not ConversionPreset preset || OutputPath() is not { } output) return;
        var request = new ConversionRequest(SourceBox.Text, output, preset);
        if (File.Exists(output) && !ConversionRules.SameFile(request.Source, output))
        {
            if (MessageBox.Show(this, $"{Path.GetFileName(output)} already exists. Replace it?", "Convert / Save",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            request = request with { Overwrite = true };
        }

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;
        var progress = new Progress<ConversionProgress>(ShowProgress);
        var service = new ConversionService(_engine);
        _finished = null;
        SetRunning(true);
        _job = Task.Run(() => service.ConvertAsync(request, progress, token));
        var result = await _job;
        _runCts.Dispose(); _runCts = null;
        SetRunning(false);
        Bar.IsIndeterminate = false;
        Bar.Value = result.State == ConversionState.Completed ? 100 : 0;
        Status.Text = result.Message;
        _finished = result.State == ConversionState.Completed ? output : null;
        FolderButton.Visibility = _finished == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetRunning(bool running)
    {
        Setup.IsEnabled = !running;
        EngineButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        StartButton.IsEnabled = !running;
        if (running) { FolderButton.Visibility = Visibility.Collapsed; Bar.Value = 0; }
    }

    private void ShowProgress(ConversionProgress p)
    {
        if (_runCts == null || _job?.IsCompleted == true) return;   // late report: the final message wins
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

    private void CancelConversion(object s, RoutedEventArgs e) { CancelButton.IsEnabled = false; _runCts?.Cancel(); }

    private void OpenOutputFolder(object s, RoutedEventArgs e)
    {
        if (_finished == null) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_finished}\"") { UseShellExecute = false }); }
        catch (Exception ex) { Status.Text = "Could not open File Explorer: " + ex.Message; }
    }

    /// <summary>False if the user chose to keep converting. Otherwise stops the encoder and waits for temp cleanup.</summary>
    public bool ConfirmStop(Window owner)
    {
        if (!Busy) return true;
        if (MessageBox.Show(owner, "A conversion is running. Cancel it?", "Convert / Save", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return false;
        _runCts?.Cancel();
        try { _job?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }   // the service never resumes on the UI thread
        return true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!ConfirmStop(this)) e.Cancel = true;
        else _probeCts?.Cancel();
        base.OnClosing(e);
    }
}
