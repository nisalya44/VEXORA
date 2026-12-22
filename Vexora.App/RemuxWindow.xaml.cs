using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Choose streams and a container. Rules live in <see cref="RemuxRules"/> and the queue.</summary>
public partial class RemuxWindow : Window
{
    private sealed class Row(MediaStreamInfo stream) : ObservableObject
    {
        public MediaStreamInfo Stream { get; } = stream;
        public int Index => Stream.Index;
        public string Type => Stream.IsAttachedPicture ? "Cover art" : Stream.Type.ToString();
        public string Details => Stream.Describe();
        public bool CanPick => Stream.Type != MediaStreamType.Data;
        private bool _picked;
        public bool Picked { get => _picked; set => SetProperty(ref _picked, value); }
    }

    private readonly ConversionHost _host;
    private readonly string? _initial;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly CancellationTokenSource _closed = new();
    private IConversionEngine? _engine;
    private SourceProbe? _probe;
    private string? _source;
    private int _request;
    private bool _custom;   // the user changed the ticks, so a new container does not reset them

    public RemuxWindow(ConversionHost host, string? current)
    {
        InitializeComponent();
        _host = host;
        _initial = current;
        Height = Math.Min(640, SystemParameters.WorkArea.Height);
        Streams.ItemsSource = _rows;
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try
            {
                var (engine, _, _) = await _host.LoadAsync();
                _engine = engine;
                if (engine == null) { Status.Text = "FFmpeg was not found. Use Locate FFmpeg in Convert / Save."; return; }
                Formats.ItemsSource = RemuxRules.Available(_host.Capabilities);
                Formats.SelectedIndex = Formats.Items.Count > 0 ? 0 : -1;
                if (_initial != null && File.Exists(_initial)) await OpenAsync(_initial);
            }
            catch (Exception ex) { Status.Text = "FFmpeg could not be used: " + ex.Message; }
        };
    }

    private ConversionPreset? Container => Formats.SelectedItem as ConversionPreset;
    private List<MediaStreamInfo> Picked => _rows.Where(r => r.Picked).Select(r => r.Stream).ToList();

    private async Task OpenAsync(string file)
    {
        if (_engine == null) return;
        int mine = ++_request;          // a newer choice wins
        _source = null; _probe = null; _rows.Clear(); _custom = false;
        SourceText.Text = file;
        Refresh();
        Status.Text = "Reading streams...";
        SourceProbe? probe = null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var engine = _engine;
            probe = await Task.Run(() => engine.ProbeAsync(file, limit.Token), limit.Token);
        }
        catch (Exception) when (!_closed.IsCancellationRequested) { }
        catch (OperationCanceledException) { return; }
        if (mine != _request || _closed.IsCancellationRequested) return;
        if (probe == null) { Status.Text = "Could not be read as media."; return; }
        _source = file; _probe = probe;
        FolderBox.Text = Path.GetDirectoryName(file) ?? "";
        foreach (var s in probe.Streams.OrderBy(s => s.Index)) _rows.Add(new Row(s));
        ApplyRecommended();
    }

    private void ApplyRecommended()
    {
        _custom = false;
        if (_probe != null && Container is { } c)
        {
            var best = RemuxRules.Recommended(c, _probe).Select(s => s.Index).ToHashSet();
            foreach (var r in _rows) r.Picked = best.Contains(r.Index);
        }
        Refresh();
    }

    private void Refresh()
    {
        AddButton.IsEnabled = false;
        Preview.Text = "";
        if (_probe == null || _source == null || Container is not { } c) { if (_engine != null) Status.Text = "Choose a media file."; return; }
        bool subtitle = RemuxRules.IsSubtitleFile(c);
        Metadata.IsEnabled = !subtitle;
        Chapters.IsEnabled = !subtitle && _probe.ChapterCount > 0;
        var picked = Picked;
        var problems = picked.Select(s => RemuxRules.WhyNot(c, s)).OfType<string>().ToList();
        var folder = FolderBox.Text.Trim();
        bool folderOk = Path.IsPathFullyQualified(folder) && Directory.Exists(folder);
        if (picked.Count > 0 && problems.Count == 0 && folderOk)
            Preview.Text = "Output: " + string.Join(", ", (subtitle ? picked : picked.Take(1).ToList())
                .Select(s => Path.GetFileName(_host.Queue.PreviewRemuxOutput(_source, subtitle ? s : null, c, folder))));
        // Say what will be left out, so nothing disappears silently.
        var left = _probe.Streams.Count - picked.Count;
        Status.Text = problems.Count > 0 ? string.Join("\n", problems)
            : picked.Count == 0 ? $"No stream selected. {c.Name} may not support any stream of this file."
            : !folderOk ? "Choose an existing destination folder."
            : $"{picked.Count} stream(s) will be copied" + (left > 0 ? $", {left} left out." : ".")
              + (subtitle && picked.Count > 1 ? " One file per subtitle." : "");
        AddButton.IsEnabled = picked.Count > 0 && problems.Count == 0 && folderOk;
    }

    private void FormatChanged(object s, SelectionChangedEventArgs e) { if (_custom) Refresh(); else ApplyRecommended(); }
    private void SelectRecommended(object s, RoutedEventArgs e) => ApplyRecommended();
    private void SelectNone(object s, RoutedEventArgs e) { _custom = true; foreach (var r in _rows) r.Picked = false; Refresh(); }
    private void PickClicked(object s, RoutedEventArgs e) { _custom = true; Refresh(); }
    private void OptionClicked(object s, RoutedEventArgs e) => Refresh();
    private void FolderChanged(object s, TextChangedEventArgs e) => Refresh();

    private async void SelectFile(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Media files|*.mp4;*.mkv;*.mov;*.webm;*.ts;*.m2ts;*.m4v;*.avi;*.m4a;*.mka;*.srt;*.ass;*.vtt|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        try { await OpenAsync(d.FileName); }
        catch (Exception ex) { Status.Text = "The file could not be opened: " + ex.Message; }
    }

    private void BrowseFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) FolderBox.Text = d.FolderName;
    }

    private void AddJob(object s, RoutedEventArgs e)
    {
        if (_probe == null || _source == null || Container is not { } c) return;
        var (added, rejected) = _host.Queue.AddRemux(_source, _probe, Picked, c, FolderBox.Text.Trim(),
            Metadata.IsChecked == true, Chapters.IsChecked == true);
        if (rejected.Count > 0)
            MessageBox.Show(this, $"Added {added}. Not added {rejected.Count}:\n\n{string.Join('\n', rejected.Take(12).Select(r => r.Reason))}", "Remux / Export");
        if (added > 0) DialogResult = true;
    }
}
