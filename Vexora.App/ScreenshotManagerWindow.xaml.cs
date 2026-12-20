using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// The Screenshot Manager: gallery, search, filters, details, bulk actions and import. Opening it never touches playback.
/// MainWindow keeps one instance. All catalogue work is in <see cref="ScreenshotManagerViewModel"/>; this class owns dialogs and the clipboard.
/// </summary>
public partial class ScreenshotManagerWindow : Window
{
    private readonly ScreenshotManagerViewModel _vm;
    private readonly Action<ScreenshotRecord, bool> _openSource;       // (record, atScreenshotTime)
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private ImageViewerWindow? _viewer;
    private bool _restoring;

    public ScreenshotManagerWindow(ScreenshotManagerViewModel vm, bool animate, Action<ScreenshotRecord, bool> openSource)
    {
        InitializeComponent();
        _vm = vm; _openSource = openSource;
        DataContext = vm;
        vm.PropertyChanged += OnVmChanged;
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); _vm.Status = ""; };
        Loaded += async (_, _) => { BindItems(); await _vm.LoadAsync(); };
        Activated += async (_, _) => { await _vm.CheckMissingAsync(); if (_vm.Filter == ScreenshotFilterKind.Missing) _vm.ApplyQuery(); };
        Closing += OnClosing;
        if (animate) Loaded += (_, _) => Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
    }

    public void CurrentMediaChanged() => _vm.CurrentMediaChanged();

    private void OnClosing(object? s, CancelEventArgs e)
    {
        _ = _vm.CommitEditsAsync();                                      // keep unsaved name / notes / tags
        _statusTimer.Stop();
        _vm.PropertyChanged -= OnVmChanged;
        _viewer?.Close();
        _restoring = true;                                               // clearing the list must not count as a selection change
        Gallery.ItemsSource = null;
        _vm.Dispose();                                                   // cancels background work, drops the catalogue subscription, releases thumbnails
    }

    private void Say(string text) { _vm.Status = text; _statusTimer.Stop(); _statusTimer.Start(); }

    // ------------------------------------------------------------------ gallery binding (selection survives refreshes)
    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScreenshotManagerViewModel.Items)) BindItems();
    }

    private void BindItems()
    {
        var keep = _vm.Selection.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        _restoring = true;
        try
        {
            Gallery.ItemsSource = _vm.Items;
            if (keep.Count > 0) foreach (var it in _vm.Items) if (keep.Contains(it.Id)) Gallery.SelectedItems.Add(it);
        }
        finally { _restoring = false; }
        var now = Gallery.SelectedItems.Cast<ScreenshotItemViewModel>().ToList();
        if (now.Count != keep.Count) _vm.SetSelection(now);              // some selected items are gone from this view
    }

    private void GallerySelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_restoring) return;
        _vm.SetSelection(Gallery.SelectedItems.Cast<ScreenshotItemViewModel>().ToList());
    }

    private void CardLoaded(object s, RoutedEventArgs e) { if ((s as FrameworkElement)?.DataContext is ScreenshotItemViewModel vm) vm.LoadThumbnail(); }
    private void CardUnloaded(object s, RoutedEventArgs e) { if ((s as FrameworkElement)?.DataContext is ScreenshotItemViewModel vm) vm.ReleaseThumbnail(); }

    private void CardRightClick(object s, MouseButtonEventArgs e)
    {
        if (s is ListBoxItem item && !item.IsSelected) { Gallery.SelectedItems.Clear(); item.IsSelected = true; }     // right-click acts on what you clicked
    }

    private void CardDoubleClick(object s, MouseButtonEventArgs e)
    {
        if (s is ListBoxItem { DataContext: ScreenshotItemViewModel vm }) { OpenViewer(vm); e.Handled = true; }
    }

    private void GalleryKeyDown(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        if (e.Key == Key.Enter && _vm.Single is { } one) { OpenViewer(one); e.Handled = true; }
        else if (e.Key == Key.Delete && _vm.HasSelection) { DeleteClick(s, e); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _vm.HasSingle) { CopyImageClick(s, e); e.Handled = true; }
    }

    private void MenuOpened(object s, RoutedEventArgs e)
    {
        bool single = _vm.HasSingle;
        foreach (var o in Gallery.ContextMenu.Items)
            if (o is MenuItem { Tag: "single" } mi) mi.IsEnabled = single;
        MenuOpenSource.IsEnabled = single && _vm.CanOpenSource;
        MenuOpenSourceAt.IsEnabled = single && _vm.CanOpenSourceAtTime;
    }

    private void FilterChecked(object s, RoutedEventArgs e)
    {
        if (_vm == null || s is not RadioButton { Tag: string tag }) return;       // fires once while the window is still being built
        if (Enum.TryParse<ScreenshotFilterKind>(tag, out var kind)) _vm.Filter = kind;
    }

    private void EditLostFocus(object s, RoutedEventArgs e) => _ = _vm.CommitEditsAsync();

    private async void FavoriteToggleClick(object s, RoutedEventArgs e)
    {
        if (_vm.Single is { } item) await _vm.SetFavoriteAsync(item, _vm.EditFavorite);
    }

    private async void FavoriteMenuClick(object s, RoutedEventArgs e)
    {
        var sel = _vm.Selection.ToList(); if (sel.Count == 0) return;
        await _vm.SetFavoriteForSelectionAsync(sel.Any(i => !i.IsFavorite));     // any not-yet favourite: mark all; otherwise clear all
    }

    // ------------------------------------------------------------------ viewer
    private void PreviewClick(object s, MouseButtonEventArgs e) { if (_vm.Single is { } i) OpenViewer(i); }

    private void ViewerClick(object s, RoutedEventArgs e) { if (_vm.Selection.FirstOrDefault() is { } i) OpenViewer(i); }

    private void OpenViewer(ScreenshotItemViewModel item)
    {
        var list = _vm.Items.Select(i => i.Record).ToList();
        int index = _vm.Items.IndexOf(item);
        if (index < 0) return;
        if (_viewer != null) { _viewer.Close(); _viewer = null; }
        _viewer = new ImageViewerWindow(list, index) { Owner = this };
        _viewer.Closed += (_, _) => _viewer = null;
        _viewer.Show();
    }

    // ------------------------------------------------------------------ single-screenshot actions
    /// <summary>The one selected screenshot, or null (with a hint when several are selected, because these actions work on a single picture).</summary>
    private ScreenshotItemViewModel? One()
    {
        if (_vm.Single is { } i) return i;
        if (_vm.HasMany) Say("Select one screenshot first.");
        return null;
    }

    private bool EnsureFile(ScreenshotItemViewModel item)
    {
        if (File.Exists(item.Record.ImagePath)) return true;
        item.IsMissing = true;
        MessageBox.Show(this, "This picture is no longer on disk:\n" + item.Record.ImagePath + "\n\nYou can remove its entry with \"Remove from catalogue\".", "Screenshot unavailable", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private void OpenExternalClick(object s, RoutedEventArgs e)
    {
        if (One() is not { } i || !EnsureFile(i)) return;
        try { Process.Start(new ProcessStartInfo(i.Record.ImagePath) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Could not open the picture: " + ex.Message, "Screenshots", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RevealClick(object s, RoutedEventArgs e)
    {
        if (One() is not { } i) return;
        try
        {
            var path = i.Record.ImagePath;
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir)) Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });   // file gone: open its folder instead
            else EnsureFile(i);
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not open File Explorer: " + ex.Message, "Screenshots", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void CopyImageClick(object s, RoutedEventArgs e)
    {
        if (One() is not { } i || !EnsureFile(i)) return;
        var path = i.Record.ImagePath;
        var bmp = await Task.Run(() => ImageInfo.Load(path));                       // decoded off the UI thread, frozen, file closed again
        if (bmp == null) { MessageBox.Show(this, "This picture could not be read.", "Copy image", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try { Clipboard.SetImage(bmp); Say("Image copied to the clipboard"); return; }
            catch (COMException) { await Task.Delay(80); }                              // another program has the clipboard open for a moment
            catch (ExternalException) { await Task.Delay(80); }
        }
        MessageBox.Show(this, "The clipboard is busy. Try again in a moment.", "Copy image", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void CopyPathClick(object s, RoutedEventArgs e)
    {
        if (One() is not { } i) return;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try { Clipboard.SetText(i.Record.ImagePath); Say("Path copied"); return; }
            catch (COMException) { await Task.Delay(80); }
            catch (ExternalException) { await Task.Delay(80); }
        }
        MessageBox.Show(this, "The clipboard is busy. Try again in a moment.", "Copy path", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void SaveAsClick(object s, RoutedEventArgs e)
    {
        if (One() is not { } i || !EnsureFile(i)) return;
        var ext = Path.GetExtension(i.Record.ImagePath).ToLowerInvariant();
        var d = new SaveFileDialog { FileName = Path.GetFileName(i.Record.ImagePath), DefaultExt = ext, AddExtension = true, Filter = $"{ext.TrimStart('.').ToUpperInvariant()} image|*{ext}|All files|*.*", OverwritePrompt = true };
        if (d.ShowDialog(this) != true) return;
        if (string.Equals(ScreenshotPaths.Normalize(d.FileName), ScreenshotPaths.Normalize(i.Record.ImagePath), StringComparison.OrdinalIgnoreCase)) { Say("That is the managed original. Choose another place."); return; }
        Say(await _vm.ExportOneAsync(i, d.FileName) ? "Copy saved: " + Path.GetFileName(d.FileName) : "Could not save the copy");
    }

    private void OpenSourceClick(object s, RoutedEventArgs e) => OpenSource(false);
    private void OpenSourceAtClick(object s, RoutedEventArgs e) => OpenSource(true);

    private void OpenSource(bool atTime)
    {
        if (One() is not { } i) return;
        var src = i.Record.SourcePath;
        if (string.IsNullOrWhiteSpace(src)) { Say("This screenshot isn't linked to a video."); return; }
        if (!File.Exists(src))
        {
            MessageBox.Show(this, "The source video is no longer available:\n" + src, "Open source media", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _openSource(i.Record, atTime);
    }

    // ------------------------------------------------------------------ catalogue actions
    private async void RemoveClick(object s, RoutedEventArgs e)
    {
        var sel = _vm.Selection.ToList(); if (sel.Count == 0) return;
        var what = sel.Count == 1 ? "this entry" : $"these {sel.Count} entries";
        if (MessageBox.Show(this, $"Remove {what} from the gallery?\n\nThe picture files stay on your disk and your videos are not touched.", "Remove from catalogue",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Say($"Removed {await _vm.RemoveFromCatalogueAsync(sel)} from the catalogue");
    }

    private async void DeleteClick(object s, RoutedEventArgs e)
    {
        var sel = _vm.Selection.ToList(); if (sel.Count == 0) return;
        string folder = _vm.CaptureFolder;
        var verdicts = sel.Select(i => ScreenshotDeletePolicy.Evaluate(i.Record, folder)).ToList();
        int outside = verdicts.Count(v => v == DeleteVerdict.NeedsExtraConfirmation);
        var what = sel.Count == 1 ? "this picture file" : $"{sel.Count} picture files";
        if (MessageBox.Show(this, $"Permanently delete {what}?\n\nThis cannot be undone. Your source videos are never deleted.", "Delete picture file",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        bool includeOriginals = false;
        if (outside > 0)
        {
            var r = MessageBox.Show(this, $"{outside} of these {(outside == 1 ? "is an image" : "are images")} you imported from somewhere else, so {(outside == 1 ? "it is" : "they are")} your own original file{(outside == 1 ? "" : "s")}.\n\nDelete {(outside == 1 ? "it" : "them")} too?\n\nYes: delete everything\nNo: delete only VEXORA's own screenshots\nCancel: delete nothing",
                "Delete imported originals", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            if (r == MessageBoxResult.Cancel) return;
            includeOriginals = r == MessageBoxResult.Yes;
        }
        var report = await _vm.DeleteFilesAsync(sel, includeOriginals);
        Say($"Deleted {report.Deleted} picture file{(report.Deleted == 1 ? "" : "s")}" + (report.Kept > 0 ? $", {report.Kept} kept" : ""));
        if (report.Problems.Count > 0)
            MessageBox.Show(this, "Some files could not be deleted and were kept in the catalogue:\n\n" + string.Join("\n", report.Problems.Take(8)) + (report.Problems.Count > 8 ? "\n..." : ""),
                "Delete picture file", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void ClearCatalogueClick(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Remove every entry from the screenshot catalogue?\n\nThe picture files stay on your disk and your videos are not touched.", "Clear catalogue",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Say($"Cleared {await _vm.ClearCatalogueAsync()} entries");
    }

    private async void ExportSelectedClick(object s, RoutedEventArgs e)
    {
        var sel = _vm.Selection.ToList(); if (sel.Count == 0) return;
        var d = new OpenFolderDialog { Title = "Choose a folder for the copies" };
        if (d.ShowDialog(this) != true) return;
        var (copied, missing, failed) = await _vm.ExportAsync(sel, d.FolderName);
        Say($"Exported {copied} picture{(copied == 1 ? "" : "s")}" + (missing > 0 ? $", {missing} missing" : "") + (failed > 0 ? $", {failed} failed" : ""));
    }

    // ------------------------------------------------------------------ folders and import
    private void OpenFolderClick(object s, RoutedEventArgs e)
    {
        try { var dir = _vm.CaptureFolder; Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Could not open the screenshot folder: " + ex.Message, "Screenshots", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void ChooseFolderClick(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Choose where new screenshots are saved" };
        if (Directory.Exists(_vm.CaptureFolder)) d.InitialDirectory = _vm.CaptureFolder;
        if (d.ShowDialog(this) != true) return;
        await _vm.ChooseCaptureFolderAsync(d.FolderName);
        Say("New screenshots will be saved in " + d.FolderName + ". Existing ones stay where they are.");
    }

    private async void ImportClick(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = ScreenshotImporter.DialogFilter, Title = "Import images" };
        if (d.ShowDialog(this) == true) await ImportFilesAsync(d.FileNames);
    }

    private async void OnDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var files = paths.Where(File.Exists).Where(ScreenshotImporter.IsSupported).ToList();
        if (files.Count == 0) { Say("Drop PNG, JPG or BMP images to import them."); return; }
        await ImportFilesAsync(files);
    }

    private async Task ImportFilesAsync(IEnumerable<string> files)
    {
        var list = files.ToList();
        var copy = MessageBox.Show(this, $"Import {list.Count} image{(list.Count == 1 ? "" : "s")}.\n\nYes: copy them into VEXORA's screenshot folder (your originals are left untouched)\nNo: leave them where they are and just list them here\nCancel: don't import",
            "Import images", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (copy == MessageBoxResult.Cancel) return;
        string? source = null;
        if (MessageBox.Show(this, "Do these images come from one video? You can link them to it so \"Open source media\" works.\n\nChoose No if you don't know: nothing is guessed.", "Link to a video?",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            var v = new OpenFileDialog { Title = "Choose the source video", Filter = "Media|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm|All files|*.*" };
            if (v.ShowDialog(this) == true) source = v.FileName;
        }
        var r = await _vm.ImportAsync(list, copy == MessageBoxResult.Yes, source);
        Say($"Imported {r.Imported}" + (r.Duplicates > 0 ? $", {r.Duplicates} already listed" : "") + (r.Invalid > 0 ? $", {r.Invalid} not a readable image" : "") + (r.Failed > 0 ? $", {r.Failed} failed" : ""));
    }
}
