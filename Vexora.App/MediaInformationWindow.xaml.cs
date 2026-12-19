using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// The one reusable Media Information window. MainWindow keeps a single instance and calls <see cref="Inspect"/> for each file.
/// Closing the window cancels any parse that is still running. Nothing here touches the player.
/// </summary>
public partial class MediaInformationWindow : Window
{
    private readonly MediaInformationViewModel _vm;

    public MediaInformationWindow(MediaInformationViewModel vm, bool animate)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.PropertyChanged += OnVmChanged;
        Closing += (_, _) => { vm.PropertyChanged -= OnVmChanged; vm.Cancel(); };
        // A short fade of the content (the Window itself cannot fade without AllowsTransparency). Honours Preferences > Smooth transitions.
        if (animate) Loaded += (_, _) => FadeIn();
    }

    private void FadeIn() => Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });

    /// <summary>Inspects <paramref name="path"/> in this window (a new file replaces the one shown).</summary>
    public async void Inspect(string path, bool forceRefresh = false)
    {
        try { await _vm.LoadAsync(path, forceRefresh); }
        catch { /* LoadAsync reports its own failures in the window; nothing may escape an async void */ }
    }

    private void OnVmChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaInformationViewModel.Banner)) ApplyBannerColours();
        else if (e.PropertyName == nameof(MediaInformationViewModel.Report)) EnsureSelectedTabVisible();
    }

    private void ApplyBannerColours()
    {
        string key = _vm.Banner.Kind switch { BannerKind.Error => "Accent", BannerKind.Warning => "Accent", _ => "Line" };
        // Theme brushes only: no hard-coded colours, so light and dark both stay readable.
        BannerBox.BorderBrush = (Brush)FindResource(key);
    }

    /// <summary>If the selected tab disappears (a different file has no video, say), fall back to Overview.</summary>
    private void EnsureSelectedTabVisible()
    {
        if (Tabs.SelectedItem is TabItem t && t.Visibility != Visibility.Visible) Tabs.SelectedIndex = 0;
    }

    private void Flash(string text)
    {
        CopyStatus.Text = text;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        timer.Tick += (_, _) => { timer.Stop(); if (CopyStatus.Text == text) CopyStatus.Text = ""; };
        timer.Start();
    }

    private bool PutOnClipboard(string? text, string done)
    {
        if (string.IsNullOrEmpty(text)) { Flash("Nothing to copy yet"); return false; }
        // The clipboard can be locked by another app for a moment; retry briefly and never crash.
        for (int i = 0; i < 4; i++)
        {
            try { Clipboard.SetDataObject(text, true); Flash(done); return true; }
            catch (System.Runtime.InteropServices.COMException) { System.Threading.Thread.Sleep(40); }
            catch { break; }
        }
        Flash("Could not access the clipboard");
        return false;
    }

    private void CopyRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InfoRow row } && row.CanCopy) PutOnClipboard(row.TextToCopy, $"Copied {row.Label}");
    }

    private void CopySummary(object sender, RoutedEventArgs e) => PutOnClipboard(_vm.SummaryText(), "Summary copied");
    private void CopyFull(object sender, RoutedEventArgs e) => PutOnClipboard(_vm.FullText(), "Full information copied");
    private void Refresh(object sender, RoutedEventArgs e) { if (_vm.CurrentPath is { } p) Inspect(p, forceRefresh: true); }
    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    /// <summary>Exports a snapshot of what is shown. The text is built before the dialog opens, so a file change meanwhile cannot alter it.</summary>
    private void Export(object sender, RoutedEventArgs e)
    {
        var report = _vm.Report;
        if (report == null || report.IsPending) { Flash("Nothing to export yet"); return; }
        var txt = _vm.FullText();
        var json = _vm.JsonText();
        string stem = Path.GetFileNameWithoutExtension(report.RequestedPath);
        var d = new SaveFileDialog
        {
            Filter = "Text file|*.txt|JSON file|*.json",
            FileName = MediaInfoFormat.SafeFileName(stem, "media") + " - media information",
            OverwritePrompt = true,
        };
        if (d.ShowDialog(this) != true) return;
        try
        {
            bool asJson = d.FilterIndex == 2 || d.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(d.FileName, (asJson ? json : txt) ?? "", new UTF8Encoding(false));
            Flash("Exported " + Path.GetFileName(d.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The file could not be saved.\n\n" + ex.Message, "Media Information", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
