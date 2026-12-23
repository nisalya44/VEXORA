using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Changes the cover art of several files. Rules live in <see cref="ArtworkBatchItem"/>; saving is one queue job per file.</summary>
public partial class ArtworkBatchWindow : Window
{
    private sealed class FileRow(string file) : ObservableObject
    {
        public ArtworkBatchItem Item { get; } = new(file);
        public string Name => Path.GetFileName(Item.Source);
        public string Format => Path.GetExtension(Item.Source).TrimStart('.').ToUpperInvariant();
        public string? JobId { get; set; }
        public BitmapImage? OwnPreview { get; set; }
        private string _state = "Waiting", _operation = "", _artwork = "?";
        public string State { get => _state; set => SetProperty(ref _state, value); }
        public string Operation { get => _operation; set => SetProperty(ref _operation, value); }
        public string Artwork { get => _artwork; set => SetProperty(ref _artwork, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<FileRow> _files = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private IConversionEngine? _engine;
    private ArtworkChoice? _shared;
    private bool _filling;
    private int _preview;     // only the newest picture preview is shown

    public ArtworkBatchWindow(ConversionHost host, string? current)
    {
        _filling = true;
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(720, SystemParameters.WorkArea.Height);
        Files.ItemsSource = _files;
        var choices = new[] { "Keep original", "Add", "Replace", "Remove" };
        CommonMode.ItemsSource = choices;
        CommonMode.SelectedIndex = 0;
        FileMode.ItemsSource = choices.Prepend("Use batch").ToArray();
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
                if (_initial != null && File.Exists(_initial) && ArtworkRules.FormatFor(_initial) != null) await AddSourcesAsync(new[] { _initial });
                else Refresh();
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    // The combo order matches ArtworkBatchOperation.
    private ArtworkBatchOperation Common => (ArtworkBatchOperation)Math.Max(0, CommonMode.SelectedIndex);
    private FileRow? Selected => Files.SelectedItems.Count == 1 ? Files.SelectedItem as FileRow : null;
    private bool Busy(FileRow row) => row.JobId != null && _host.Queue.Find(row.JobId)?.Status is QueueStatus.Queued or QueueStatus.Running;

    /// <summary>Shows what each file would get. A file with a job keeps showing that job's progress or result.</summary>
    private void Refresh()
    {
        if (SaveButton == null) return;
        int ready = 0;
        foreach (var row in _files)
        {
            if (row.JobId != null) continue;
            var plan = row.Item.Plan(Common, _shared);
            row.Operation = plan.Operation == ArtworkBatchOperation.Keep ? "Keep original" : plan.Operation.ToString();
            if (row.Item.Probe == null && row.Item.ProbeError == null && row.Item.Format != null) continue;
            if (plan.Edit != null) ready++;
            row.State = plan.Problem ?? (plan.Edit == null ? "Keeping original" : "Ready");
        }
        bool folderOk = Directory.Exists(FolderBox.Text.Trim()) && Path.IsPathFullyQualified(FolderBox.Text.Trim());
        SaveButton.IsEnabled = ready > 0 && folderOk;
        Status.Text = _files.Count == 0 ? "Add the media files to change."
            : !folderOk ? "Choose an existing destination folder."
            : ready == 0 && _files.All(r => (r.Item.Override ?? Common) == ArtworkBatchOperation.Keep)
                ? "Nothing to save yet. Set Operation to Add, Replace or Remove."
            : $"{ready} of {_files.Count} file(s) ready to save.";
        if (ready == 0) Update();
    }

    /// <summary>New choices replace the earlier results of files that are not being saved right now.</summary>
    private void Changed(IEnumerable<FileRow> rows)
    {
        foreach (var row in rows.Where(r => !Busy(r))) row.JobId = null;
        Refresh();
    }

    /// <summary>Fills the "Selected file" tab from the one highlighted file.</summary>
    private void ShowFile()
    {
        var row = Selected;
        FileHint.Text = row?.Name ?? "Select one file in the list to give it its own settings.";
        FilePanel.IsEnabled = row?.Item.Probe != null;
        _filling = true;
        FileMode.SelectedIndex = row?.Item.Override is { } own ? 1 + (int)own : 0;
        var pictures = row?.Item.Pictures ?? Array.Empty<MediaStreamInfo>();
        PictureBox.ItemsSource = pictures.Select((p, i) => $"Picture {i + 1} of {pictures.Count}  (stream {p.Index}, {p.Codec})").ToList();
        PictureBox.SelectedIndex = pictures.ToList().FindIndex(p => p.Index == row?.Item.SelectedPicture);
        PictureBox.IsEnabled = pictures.Count > 1;
        _filling = false;
        OwnImageView.Source = row?.OwnPreview;
        OwnInfo.Text = row?.Item.OwnImage is { } image ? image.Info.Describe() : "Uses the shared image";
        UseSharedButton.IsEnabled = row?.Item.OwnImage != null;
        _ = ShowPictureAsync(row);
    }

    private async Task ShowPictureAsync(FileRow? row)
    {
        int mine = ++_preview;
        CurrentImage.Source = null;
        CurrentInfo.Text = "";
        if (_engine == null || row?.Item.Probe == null) return;
        if (row.Item.SelectedPicture is not { } stream)
        {
            CurrentInfo.Text = row.Item.Pictures.Count == 0 ? "No artwork" : "Choose a picture to see it.";
            return;
        }
        try
        {
            var engine = _engine;
            var data = await Task.Run(() => engine.PictureAsync(row.Item.Source, stream, _closed.Token), _closed.Token);
            if (mine != _preview) return;
            CurrentImage.Source = data == null ? null : ArtworkWindow.Bitmap(data);
            CurrentInfo.Text = data == null ? "This picture could not be read." : ArtworkRules.Inspect(data)?.Describe() ?? "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (mine == _preview) CurrentInfo.Text = "The picture could not be read: " + ex.Message; }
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
                    else row.Artwork = row.Item.Pictures.Count == 0 ? "None"
                        : $"{row.Item.Pictures.Count} ({string.Join(", ", row.Item.Pictures.Select(p => p.Codec))})";
                }
                finally { _reading.Release(); }
                if (ReferenceEquals(row, Files.SelectedItem)) ShowFile();
                Refresh();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Asks for an image; null when cancelled or unusable.</summary>
    private (ArtworkChoice Choice, BitmapImage Preview)? PickImage()
    {
        var d = new OpenFileDialog { Filter = "JPEG or PNG|*.jpg;*.jpeg;*.png" };
        if (d.ShowDialog(this) != true) return null;
        var (image, error) = ArtworkRules.ReadImage(d.FileName);
        BitmapImage? preview = null;
        if (image != null)
            try { preview = ArtworkWindow.Bitmap(File.ReadAllBytes(d.FileName)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        if (image == null || preview == null) { Status.Text = error ?? "The image is damaged and cannot be shown."; return null; }
        return (new ArtworkChoice(d.FileName, image), preview);
    }

    private void ChooseShared(object s, RoutedEventArgs e)
    {
        if (PickImage() is not { } picked) return;
        _shared = picked.Choice;
        SharedImage.Source = picked.Preview;
        SharedInfo.Text = picked.Choice.Info.Describe();
        Changed(_files.Where(r => r.Item.OwnImage == null));
    }

    private void ChooseOwn(object s, RoutedEventArgs e)
    {
        if (Selected is not { } row || PickImage() is not { } picked) return;
        row.Item.OwnImage = picked.Choice;
        row.OwnPreview = picked.Preview;
        ShowFile();
        Changed(new[] { row });
    }

    private void UseShared(object s, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;
        row.Item.OwnImage = null;
        row.OwnPreview = null;
        ShowFile();
        Changed(new[] { row });
    }

    private void CommonModeChanged(object s, SelectionChangedEventArgs e) { if (!_filling) Changed(_files.Where(r => r.Item.Override == null)); }

    private void FileModeChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling || Selected is not { } row) return;
        row.Item.Override = FileMode.SelectedIndex <= 0 ? null : (ArtworkBatchOperation)(FileMode.SelectedIndex - 1);
        Changed(new[] { row });
    }

    private void PictureChanged(object s, SelectionChangedEventArgs e)
    {
        if (_filling || Selected is not { } row || PictureBox.SelectedIndex < 0) return;
        row.Item.Target = row.Item.Pictures[PictureBox.SelectedIndex].Index;
        Changed(new[] { row });
        _ = ShowPictureAsync(row);
    }

    private void Save(object s, RoutedEventArgs e)
    {
        var rows = _files.Where(r => r.JobId == null).ToList();
        var (added, rejected) = _host.Queue.AddArtworkBatch(rows.Select(r => r.Item).ToList(), Common, _shared, FolderBox.Text.Trim());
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
        var patterns = string.Join(';', ArtworkRules.Formats.Select(f => "*" + f.Extension));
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
