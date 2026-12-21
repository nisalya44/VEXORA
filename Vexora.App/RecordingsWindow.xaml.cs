using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vexora.Core;
namespace Vexora.App;

public partial class RecordingsWindow : Window
{
    private sealed class Row : INotifyPropertyChanged
    {
        public RecordingEntry Entry = null!;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Title => Entry.Title;
        public string Badge => Entry.Missing ? "⚠ Missing file" : Entry.Status switch
        {
            RecordingStatus.Recording => "● Recording", RecordingStatus.Completed => "✔ Completed",
            RecordingStatus.Failed => "✖ Failed", _ => "◐ Interrupted",
        };
        public Brush Color => Entry.Missing ? Brushes.Gray : Entry.Status switch
        {
            RecordingStatus.Recording => Brushes.Red, RecordingStatus.Completed => Brushes.MediumSeaGreen,
            RecordingStatus.Failed => Brushes.OrangeRed, _ => Brushes.Orange,
        };
        public string Details => string.Join("  ·  ", new[]
        {
            Entry.Channel, Entry.Programme,
            Entry.StartUtc.ToLocalTime().ToString("g") + (Entry.Inferred ? " (from file)" : ""),
            Entry.DurationSeconds is { } d ? TimeSpan.FromSeconds(d).ToString(@"hh\:mm\:ss") : "",
            $"{Entry.Bytes / 1048576.0:F1} MB", Path.GetExtension(Entry.Path).TrimStart('.').ToUpperInvariant(),
            Entry.Source == RecordingSource.Unknown ? "Found on disk" : Entry.Source.ToString(),
        }.Where(x => x.Length > 0));
        public void Set(RecordingEntry e)
        {
            if (Entry == e) return;
            Entry = e; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    private readonly RecordingLibraryService _service;
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, Row> _rows = new();
    private readonly bool _ready;

    public RecordingsWindow(RecordingLibraryService service, MainViewModel vm)
    {
        InitializeComponent();
        _service = service; _vm = vm;
        Filter.ItemsSource = new[] { "All", "Completed", "Recording", "Failed", "Interrupted", "Missing" };
        Sort.ItemsSource = Enum.GetValues<RecordingSort>();
        Filter.SelectedIndex = 0; Sort.SelectedIndex = 0;
        _ready = true;
        ApplyLayout();
        service.Library.Changed += Fill;
        Closed += (_, _) => service.Library.Changed -= Fill;
        service.Refresh();
        Fill();
    }

    private void Fill()
    {
        if (!_ready) return;
        var shown = RecordingLibrary.Query(_service.Library.Items, Search.Text, Filter.SelectedItem as string, (RecordingSort)Sort.SelectedItem)
            .Select(e =>
            {
                if (!_rows.TryGetValue(e.Id, out var row)) _rows[e.Id] = row = new Row();
                row.Set(e);
                return row;
            }).ToList();
        // rebuild only when the set or order changes, so size updates keep the selection and scroll position
        if (!List.Items.Cast<Row>().SequenceEqual(shown))
        {
            var selected = List.SelectedItems.Cast<Row>().ToList();
            List.Items.Clear();
            foreach (var r in shown) List.Items.Add(r);
            foreach (var r in selected.Where(shown.Contains)) List.SelectedItems.Add(r);
        }
        Empty.Text = shown.Count > 0 ? "" : _service.Library.Items.Count == 0
            ? "📼 No recordings yet.\nRecord a channel from the IPTV Channel Manager and it will show up here."
            : "No recordings match your search or filter.";
        Info.Text = _service.SaveError ?? $"{shown.Count} of {_service.Library.Items.Count} recordings";
    }

    private void ApplyLayout()
    {
        bool cards = Cards.IsChecked == true;
        List.ItemTemplate = (DataTemplate)Resources[cards ? "Card" : "Row"];
        var panel = new FrameworkElementFactory(cards ? typeof(WrapPanel) : typeof(StackPanel));
        List.ItemsPanel = new ItemsPanelTemplate(panel);
    }

    private void Changed(object s, EventArgs e) => Fill();
    private void LayoutChanged(object s, RoutedEventArgs e) => ApplyLayout();
    private void Refresh(object s, RoutedEventArgs e) { _service.Refresh(); Fill(); }
    private void Play(object s, RoutedEventArgs e) => PlaySelected();

    private void DoubleClicked(object s, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: Row }) PlaySelected();
    }

    private void ListKey(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PlaySelected();
        else if (e.Key == Key.Delete) Delete(s, e);
    }

    private void PlaySelected()
    {
        if (List.SelectedItem is not Row r) return;
        var path = r.Entry.Path;
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _service.Refresh();
            MessageBox.Show(this, "This recording is missing or cannot be opened.", Title);
            return;
        }
        _vm.PlayPath(path);      // same pipeline as any local file: resume rules and no duplicate playlist entry
        Owner?.Activate();
    }

    private void Delete(object s, RoutedEventArgs e)
    {
        var ids = List.SelectedItems.Cast<Row>().Select(r => r.Entry.Id).ToList();
        if (ids.Count == 0) return;
        if (MessageBox.Show(this, $"Move {ids.Count} recording(s) to the Recycle Bin?\nMissing files are only removed from this list.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var errors = _service.Delete(ids);
        if (errors.Count > 0) MessageBox.Show(this, string.Join("\n", errors.Take(10)), "Some recordings were not deleted");
    }

    private void OpenFolder(object s, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RecordingController.Folder);
        _service.Refresh();
        Process.Start(new ProcessStartInfo(RecordingController.Folder) { UseShellExecute = true });
    }
}
