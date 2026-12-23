using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Vexora.Core;
namespace Vexora.App;

public partial class PreferencesWindow : Window
{
    private static readonly string[] Titles = { "General", "Appearance", "Playback", "Library", "Playlist", "Keyboard Shortcuts", "Advanced", "Audio, Video & Codecs" };
    private static readonly string[] Subtitles =
    {
        "Startup, window and session behaviour.",
        "Theme, colours and the size of the interface. Changes apply to the whole application immediately.",
        "Defaults for volume, speed, seeking and resuming.",
        "How VEXORA scans your media folders. Library folders and history are never changed by these options.",
        "How playlists open, save and start.",
        "Change the keys used to control playback. Conflicts are never allowed.",
        "Storage, backups, reset options and application information.",
        "Interface behaviour, audio, video, subtitle and codec options, as in VLC."
    };
    private static readonly string?[] Sections = { "General", "Appearance", "Playback", "Library", "Playlist", "Shortcuts", null, "Engine" };

    private readonly SettingsService _settings;
    private readonly PreferencesViewModel _vm;
    private UIElement[]? _pages;
    private ShortcutRow? _capture;

    public PreferencesWindow(SettingsService settings, PreferencesActions actions)
    {
        InitializeComponent();
        _settings = settings;
        _vm = new PreferencesViewModel(settings, actions);
        DataContext = _vm;
        _pages = new UIElement[] { Page0, Page1, Page2, Page3, Page4, Page5, Page6, Page7 };
        ShowPage(0);
        ApplySavedBounds();
        ApplyScale();
        settings.Changed += OnSettingsChanged;
        Closing += (_, _) => SaveBounds();
        Closed += (_, _) => { _settings.Changed -= OnSettingsChanged; _vm.Dispose(); };
    }

    // ---------------------------------------------------------------- window size and position
    private void ApplySavedBounds()
    {
        var b = _settings.Current.Session.PreferencesWindow;
        if (b == null || !b.IsValid()) return;
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
        Width = Math.Clamp(b.Width, MinWidth, Math.Max(MinWidth, vw));
        Height = Math.Clamp(b.Height, MinHeight, Math.Max(MinHeight, vh));
        if (b.Left + Width > vl + 120 && b.Left < vl + vw - 120 && b.Top >= vt - 10 && b.Top < vt + vh - 80)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = b.Left; Top = b.Top;
        }
    }

    private void SaveBounds()
    {
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        var snap = new WindowBounds { Left = r.Left, Top = r.Top, Width = r.Width, Height = r.Height };
        if (!snap.IsValid()) return;
        _settings.Current.Session.PreferencesWindow = snap;
        _settings.Save();
    }

    private void OnSettingsChanged(string section)
    {
        if (section == "Appearance" || section == SettingsService.All) ApplyScale();
    }

    private void ApplyScale()
    {
        double f = _settings.Current.Appearance.UiScale / 100.0;
        Root.LayoutTransform = Math.Abs(f - 1) < 0.001 ? Transform.Identity : new ScaleTransform(f, f);
    }

    // ---------------------------------------------------------------- navigation
    private void NavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pages == null || Nav.SelectedIndex < 0) return;
        ShowPage(Nav.SelectedIndex);
    }

    private void ShowPage(int index)
    {
        if (_pages == null) return;
        StopCapture();
        for (int i = 0; i < _pages.Length; i++) _pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = Titles[index];
        PageSubtitle.Text = Subtitles[index];
        ResetSectionBtn.Visibility = Sections[index] == null ? Visibility.Collapsed : Visibility.Visible;
        ResetSectionBtn.Content = index == 5 ? "Restore default shortcuts" : "Reset this section";
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private bool Confirm(string text, string title, MessageBoxImage icon = MessageBoxImage.Question) =>
        MessageBox.Show(this, text, title, MessageBoxButton.YesNo, icon, MessageBoxResult.No) == MessageBoxResult.Yes;

    // ---------------------------------------------------------------- resets
    private void ResetSectionClick(object sender, RoutedEventArgs e)
    {
        var section = Sections[Math.Max(0, Nav.SelectedIndex)];
        if (section == null) return;
        var name = Titles[Nav.SelectedIndex];
        if (!Confirm($"Reset the {name} page to its default values?\n\nOther pages, your library, playlists and history are not affected.", "Reset section")) return;
        _vm.ResetSection(section);
        _vm.Flash($"{name} reset to defaults.");
    }

    private void RestoreShortcutsClick(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Restore every keyboard shortcut to its default?", "Restore default shortcuts")) return;
        _vm.ResetSection("Shortcuts");
        _vm.ShortcutMessage = "All shortcuts restored to their defaults."; _vm.ShortcutMessageIsError = false;
    }

    private void SubtitleKeysClick(object sender, RoutedEventArgs e) =>
        new SubtitleKeysWindow(new Vexora.Infrastructure.SubtitleKeyStore(((PreferencesViewModel)DataContext).DataFolder)) { Owner = this }.ShowDialog();

    private void ResetAllClick(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Reset ALL preferences to their defaults?\n\n" +
                     "This resets every Preferences page, the keyboard shortcuts, equalizer, subtitle style and audio output device.\n\n" +
                     "Not affected: library folders, recent history, saved playlists, resume positions and your media files.",
                     "Restore default preferences", MessageBoxImage.Warning)) return;
        _vm.ResetAll();
        _vm.Flash("All preferences were reset to their defaults.");
    }

    // ---------------------------------------------------------------- keyboard shortcut capture
    private void ShortcutClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ShortcutRow row) return;
        StopCapture();
        _capture = row;
        row.IsCapturing = true;
        _vm.ShortcutMessage = $"Press the new shortcut for \"{row.Label}\"  (Esc cancels)";
        _vm.ShortcutMessageIsError = false;
    }

    private void StopCapture()
    {
        if (_capture == null) return;
        _capture.IsCapturing = false;
        _capture = null;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => StopCapture();   // a click on a shortcut button then starts a new capture
    private void OnDeactivated(object sender, EventArgs e) => StopCapture();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capture == null) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            StopCapture();
            _vm.ShortcutMessage = ""; _vm.ShortcutMessageIsError = false;
            return;
        }
        // Waiting for the real key: a modifier on its own is not a shortcut.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.System or Key.None or Key.ImeProcessed or Key.DeadCharProcessed) return;

        if (!ShortcutMap.TryFromKeyEvent(key, Keyboard.Modifiers, out var gesture, out var error)) { _vm.ReportShortcutProblem(error); return; }
        if (_vm.TryAssign(_capture, gesture)) StopCapture();     // on a conflict the message is shown and capture stays on
    }

    // ---------------------------------------------------------------- advanced
    private void OpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(_vm.DataFolder);
            Process.Start(new ProcessStartInfo(_vm.DataFolder) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(this, "The folder could not be opened.\n\n" + ex.Message, "Open data folder"); }
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        var d = new SaveFileDialog
        {
            Filter = "VEXORA preferences backup|*.json", FileName = $"vexora-preferences-{DateTime.Now:yyyyMMdd}.json", AddExtension = true, DefaultExt = ".json"
        };
        if (d.ShowDialog(this) != true) return;
        var error = _vm.ExportTo(d.FileName);
        if (error != null) MessageBox.Show(this, "The backup could not be written.\n\n" + error, "Export preferences", MessageBoxButton.OK, MessageBoxImage.Error);
        else _vm.Flash("Preferences exported to " + System.IO.Path.GetFileName(d.FileName));
    }

    private void ImportClick(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "VEXORA preferences backup|*.json|All files|*.*" };
        if (d.ShowDialog(this) != true) return;
        if (!_vm.ReadBackup(d.FileName, out var parsed, out var message) || parsed == null)
        {
            MessageBox.Show(this, message + "\n\nYour current preferences were not changed.", "Import preferences", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var extra = message.Length > 0 ? "\n\n" + message : "";
        if (!Confirm("Replace your current preferences with the ones in this backup?" + extra +
                     "\n\nYour library folders, history, playlists and resume positions are not affected.", "Import preferences")) return;
        _vm.ApplyBackup(parsed);
        _vm.Flash("Preferences imported.");
    }

    private void ClearRecentClick(object sender, RoutedEventArgs e)
    {
        int n = _vm.RecentCount;
        if (n == 0) { _vm.Flash("Recent history is already empty."); return; }
        if (!Confirm($"Remove all {n} entries from Recent History?\nYour media files are not deleted.", "Clear recent history", MessageBoxImage.Warning)) return;
        _vm.ClearRecentHistory();
        _vm.Flash("Recent history cleared.");
    }

    private async void RemoveFoldersClick(object sender, RoutedEventArgs e)
    {
        int n = _vm.LibraryFolderCount;
        if (n == 0) { _vm.Flash("There are no library folders."); return; }
        if (!Confirm($"Remove all {n} folders from your media library?\nThe folders and files on disk are not touched.", "Remove library folders", MessageBoxImage.Warning)) return;
        await _vm.RemoveAllLibraryFolders();
        _vm.Flash("Library folders removed.");
    }

    private void ClearResumeClick(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Forget where every file was stopped?\nThey will all start from the beginning next time.", "Clear resume positions", MessageBoxImage.Warning)) return;
        _vm.ClearResumePositions();
        _vm.Flash("Resume positions cleared.");
    }
}
