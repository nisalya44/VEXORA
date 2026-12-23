using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Preview, extract and change cover art. Rules live in <see cref="ArtworkRules"/>; saving is a queue job.</summary>
public partial class ArtworkWindow : Window
{
    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly CancellationTokenSource _closed = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private string? _source, _jobId;
    private IReadOnlyList<MediaStreamInfo> _pictures = Array.Empty<MediaStreamInfo>();
    private byte[]? _current;       // the selected picture, as stored in the file
    private ArtworkEdit? _pending;
    private bool _busy, _filling;

    public ArtworkWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(640, SystemParameters.WorkArea.Height);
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
                OpenButton.IsEnabled = true;
                if (_initial != null && File.Exists(_initial) && ArtworkRules.FormatFor(_initial) != null) await LoadFileAsync(_initial);
                else Status.Text = "Open a media file to see its artwork.";
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private MediaStreamInfo? Picture =>
        PictureList.SelectedIndex >= 0 && PictureList.SelectedIndex < _pictures.Count ? _pictures[PictureList.SelectedIndex] : null;

    private bool Running => _jobId != null && _host.Queue.Find(_jobId)?.Status is QueueStatus.Queued or QueueStatus.Running;

    private async Task LoadFileAsync(string path)
    {
        if (_engine == null || _busy) return;
        _busy = true;
        OpenButton.IsEnabled = false;
        try
        {
            _probe = null; _jobId = null; _current = null; _pending = null;
            _pictures = Array.Empty<MediaStreamInfo>();
            PictureList.ItemsSource = null;
            PictureList.Visibility = Visibility.Collapsed;
            CurrentImage.Source = null;
            CurrentInfo.Text = "";
            Bar.Value = 0;
            _source = Path.GetFullPath(path);
            SourceBox.Text = _source;
            FolderBox.Text = Path.GetDirectoryName(_source) ?? "";
            if (ArtworkRules.FormatFor(_source) == null)
            {
                Status.Text = "Artwork is not supported for this file type. Supported: "
                    + string.Join(", ", ArtworkRules.Formats.Select(f => f.Extension)) + ".";
                return;
            }
            Status.Text = "Reading...";
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var engine = _engine;
            var file = _source;
            var probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
            if (probe == null) { Status.Text = "The file could not be read as media."; return; }
            _probe = probe;
            _pictures = ArtworkRules.Pictures(probe);
            _filling = true;
            PictureList.ItemsSource = _pictures.Select((p, i) => $"Picture {i + 1} of {_pictures.Count}  (stream {p.Index}, {p.Codec})").ToList();
            PictureList.SelectedIndex = _pictures.Count > 0 ? 0 : -1;
            PictureList.Visibility = _pictures.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            _filling = false;
            await ShowPictureAsync();
            Status.Text = _pictures.Count == 0 ? "This file has no artwork." : "The original file is never modified.";
        }
        catch (OperationCanceledException) { if (!_closed.IsCancellationRequested) Status.Text = "Reading the file took too long."; }
        catch (Exception ex) { Status.Text = "The file could not be read: " + ex.Message; }
        finally { _filling = false; _busy = false; OpenButton.IsEnabled = true; ShowPending(); }
    }

    private async Task ShowPictureAsync()
    {
        _current = null;
        CurrentImage.Source = null;
        CurrentInfo.Text = "No artwork";
        if (_engine == null || _source == null || Picture is not { } p) return;
        var engine = _engine;
        var file = _source;
        _current = await Task.Run(() => engine.PictureAsync(file, p.Index, _closed.Token), _closed.Token);
        if (_current == null) { CurrentInfo.Text = "This picture could not be read."; return; }
        CurrentInfo.Text = ArtworkRules.Inspect(_current)?.Describe() ?? $"{p.Codec}  •  {_current.Length / 1024.0:N1} KB";
        CurrentImage.Source = Bitmap(_current);
    }

    internal static BitmapImage? Bitmap(byte[] data)
    {
        try
        {
            var image = new BitmapImage();
            using var stream = new MemoryStream(data);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 600;       // preview only; a huge cover need not be held at full size
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException or FileFormatException) { return null; }
    }

    /// <summary>Shows the result of the pending change and enables what is possible.</summary>
    private void ShowPending()
    {
        if (SaveButton == null) return;
        var format = _source == null ? null : ArtworkRules.FormatFor(_source);
        bool idle = !_busy && !Running && _probe != null && format != null;
        var action = _pictures.Count == 0 ? ArtworkAction.Add : ArtworkAction.Replace;
        var cannotSet = format == null || _probe == null ? null : ArtworkRules.WhyNot(format, _probe, action, Picture?.Index);
        var cannotRemove = format == null || _probe == null || Picture == null ? null : ArtworkRules.WhyNot(format, _probe, ArtworkAction.Remove, Picture.Index);

        ChooseButton.Content = action == ArtworkAction.Add ? "Add image..." : "Replace image...";
        ChooseButton.IsEnabled = idle && cannotSet == null;
        ChooseButton.ToolTip = cannotSet;
        RemoveButton.IsEnabled = idle && Picture != null && cannotRemove == null;
        RemoveButton.ToolTip = cannotRemove;
        ToolTipService.SetShowOnDisabled(ChooseButton, true);
        ToolTipService.SetShowOnDisabled(RemoveButton, true);
        ExtractButton.IsEnabled = !_busy && _current != null;
        UndoButton.IsEnabled = idle && _pending != null;
        bool saved = _jobId != null && _host.Queue.Find(_jobId)?.Status == QueueStatus.Completed;
        SaveButton.IsEnabled = idle && !saved && _pending != null && Directory.Exists(FolderBox.Text.Trim());

        if (_pending == null)
        {
            NewImage.Source = CurrentImage.Source;
            NewInfo.Text = cannotSet ?? "No change";
        }
        else if (_pending.Action == ArtworkAction.Remove)
        {
            NewImage.Source = null;
            NewInfo.Text = "This picture will be removed.";
        }
    }

    private void ChooseImage(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "JPEG or PNG|*.jpg;*.jpeg;*.png" };
        if (d.ShowDialog(this) != true) return;
        var (image, error) = ArtworkRules.ReadImage(d.FileName);
        BitmapImage? preview = null;
        if (image != null)
            try { preview = Bitmap(File.ReadAllBytes(d.FileName)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        if (image == null || preview == null) { Status.Text = error ?? "The image is damaged and cannot be shown."; return; }
        _pending = new(Picture == null ? ArtworkAction.Add : ArtworkAction.Replace, Picture?.Index, d.FileName, image.Sha256, image.Png);
        _jobId = null;
        NewImage.Source = preview;
        NewInfo.Text = image.Describe();
        Status.Text = "Press Save copy to write the change.";
        ShowPending();
    }

    private void Remove(object s, RoutedEventArgs e)
    {
        if (Picture is not { } p) return;
        _pending = new(ArtworkAction.Remove, p.Index);
        _jobId = null;
        Status.Text = "Press Save copy to write the change.";
        ShowPending();
    }

    private void Undo(object s, RoutedEventArgs e) { _pending = null; Status.Text = "Change discarded."; ShowPending(); }

    private async void Extract(object s, RoutedEventArgs e)
    {
        if (_current is not { } data || _source == null) return;
        var png = ArtworkRules.Inspect(data)?.Png;
        var extension = png == true ? ".png" : png == false ? ".jpg" : ".img";
        var d = new SaveFileDialog { FileName = Path.GetFileNameWithoutExtension(_source) + "_cover" + extension,
            Filter = $"Image|*{extension}", DefaultExt = extension, OverwritePrompt = true };
        if (d.ShowDialog(this) != true) return;
        if (ConversionRules.SameFile(d.FileName, _source)) { Status.Text = "The source file cannot be overwritten."; return; }
        try
        {
            await File.WriteAllBytesAsync(d.FileName, data, _closed.Token);
            Status.Text = "Extracted " + Path.GetFileName(d.FileName);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status.Text = "The picture could not be saved: " + ex.Message; }
    }

    private void Save(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null || _pending == null) return;
        var (job, error) = _host.Queue.AddArtwork(_source, _probe, _pending, FolderBox.Text.Trim());
        if (job == null) { Status.Text = error ?? "The change could not be saved."; return; }
        _jobId = job.Id;
        Bar.Value = 0;
        _host.Queue.RunJob(job.Id);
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
            if (job.Status == QueueStatus.Completed) Bar.Value = 100;
            Status.Text = job.Status switch
            {
                QueueStatus.Queued => _host.Queue.Notice.Length > 0 ? _host.Queue.Notice : "Waiting for the queue...",
                QueueStatus.Running => "Saving...",
                QueueStatus.Completed => $"✓ Saved {Path.GetFileName(job.Output)}\n{job.Message}",
                _ => $"Not saved. {job.Message}",
            };
        }
        ShowPending();
    }

    private async void PictureChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        _pending = null;
        if (!Running) _jobId = null;
        try { await ShowPictureAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status.Text = "The picture could not be read: " + ex.Message; }
        ShowPending();
    }

    private void FolderChanged(object s, TextChangedEventArgs e) => ShowPending();

    private async void SelectFile(object s, RoutedEventArgs e)
    {
        var patterns = string.Join(';', ArtworkRules.Formats.Select(f => "*" + f.Extension));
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
