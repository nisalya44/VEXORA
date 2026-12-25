using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public partial class MainWindow : Window
{
    private readonly VlcPlayer _player;
    private RecordingController? _recorder;
    private RecordingController Recorder => _recorder ??= new RecordingController(_player.CreateRecordingEngine());
    private readonly SettingsService _settings;
    private readonly MainViewModel _vm;
    private readonly LibraryViewModel _lib;
    private readonly PlaylistManager _mgr;
    private readonly AvManager _av;
    private readonly VideoManager _video;
    private readonly BookmarkManager _bookmarks;
    private readonly ChapterManager _chapters;
    private readonly ContinueWatchingManager _cw;
    private readonly ShortcutMap _keys = new();
    private readonly ScreenshotStore _shotStore = new();
    private readonly ScreenshotCaptureService _shots;
    private IptvStore? _iptvStore; private IptvManagerWindow? _iptvWin;
    private VideoEffectsWindow? _fxWin; private EqualizerWindow? _eqWin; private AudioMixerWindow? _mixWin; private SyncWindow? _syncWin; private SubtitleSettingsWindow? _subWin; private PreferencesWindow? _prefWin; private MediaInformationWindow? _infoWin; private ScreenshotManagerWindow? _shotWin; private readonly ThumbnailCache _thumbs = new(); private MediaInspectionService? _inspect;
    private Point _dragStart; private MediaItem? _dragItem;
    private bool _syncingStartup;
    private const string Media = "Media|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm;*.mp3;*.flac;*.wav;*.m4a;*.aac;*.opus;*.wma;*.ogg|All files|*.*";

    public MainWindow(JsonLibraryStore store, SettingsService settings)
    {
        Loaded += (_, _) => WatchWelcome();
        Closed += (_, _) => _welcomeTimer.Stop();
        _player = new VlcPlayer(() => settings.Current.Playback.Engine, () => settings.Current.Video, () => settings.Current.AudioMixer,
            () => LowEnd.Active(settings.Current.Playback.LowEndMode));
        InitializeComponent();
        _settings = settings;
        _conversions = new ConversionHost(settings.DataDirectory);
        ApplyWindowState();                       // before the first frame, so the window never jumps
        _vm = new MainViewModel(_player, settings);
        _mgr = new PlaylistManager(_vm, store, settings);
        _vm.Manager = _mgr;
        _av = new AvManager(_vm, _player, settings);
        _video = new VideoManager(_vm, _player, new VlcVideoEffects(_player.Native), settings);
        _bookmarks = new BookmarkManager(_vm, settings);
        _chapters = new ChapterManager(_vm, new VlcChapters(_player.Native));
        _shots = new ScreenshotCaptureService(_shotStore, ImageInfo.ReadSize);
        DataContext = _vm;
        Overlay.DataContext = _vm;
        BookmarkPanel.DataContext = _bookmarks;
        _cw = new ContinueWatchingManager(_vm, settings);
        ContinuePanel.DataContext = _cw;
        WireTimeline();
        _lib = new LibraryViewModel(store, new MediaScanner(), settings, () => _inspect ??= new MediaInspectionService(_player.CreateMediaInspector()));
        LibPanel.DataContext = _lib;
        _lib.ViewUpdating += LibViewUpdating;
        _lib.ViewUpdated += LibViewUpdated;
        _lib.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LibraryViewModel.ViewMode)) Dispatcher.BeginInvoke(new Action(RestoreLibSelection), DispatcherPriority.Loaded); };
        RecentPanel.DataContext = _lib;
        _vm.Opened += path => { if (settings.Current.Playback.Engine.SaveRecentItems) _lib.Record(path); };
        _dataDirectory = store.DataDirectory;
        _vm.Completed += path =>
        {
            try { new Vexora.Infrastructure.TitleRecordStore(System.IO.Path.Combine(_dataDirectory, "titles.json")).MarkWatched(path); _moviesTv?.Refresh(); _mgr.Smart?.TitlesChanged(); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { _vm.Status = "Could not save watched state"; }
        };
        var smart = new SmartPlaylistManager(store.DataDirectory, _mgr, _vm);
        _mgr.Smart = smart;
        _lib.RowsPublished += smart.Update;
        _lib.HistoryMatters = () => smart.UsesHistory;
        _vm.Opened += _ => _shotWin?.CurrentMediaChanged();           // keeps the "Current media" view in step with what plays
        _vm.ConfirmResume = AskResume;
        _vm.SubtitleSearchRequested += path => { ShowMainForDialog(); FindSubtitles(path); };
        RebuildShortcuts();
        StartShotButtonWatch();
        StartVisualizer();
        StartShellOpen();
        StartControlBarWatch();
        StartSeekPreview();
        ApplyScale();
        settings.Changed += OnSettingsChanged;
        Loaded += async (_, _) =>
        {
            await _mgr.LoadAsync();
            await _mgr.Smart!.LoadAsync();
            await _shotStore.LoadAsync();
            _av.Load();
            _video.Load();
            RestoreSession();
            SyncStartup(interactive: false);
            _playlistReady = true;
            await _lib.LoadAsync();
        };
        Loaded += (_, _) => _recordings ??= new RecordingLibraryService(_settings.DataDirectory, Recorder, () => _epg?.Recordings?.Scheduler);
        Loaded += (_, _) => { StartReminders(); Epg.Recordings ??= new RecordingSchedules(_settings.DataDirectory, Epg, Recorder); };
        Video.Loaded += (_, _) => Video.MediaPlayer = _player.Native;
        Overlay.KeyDown += Keys;
        StartMouseWheel();
        StartVlcStyleBehaviour();
        StartMiniPlayer();
        // The video lives in its own overlay window. Without this the first click on the video leaves keyboard focus in a window
        // that has nothing focusable, so F, Space, Esc and the other shortcuts did nothing until you clicked the title bar.
        Overlay.Loaded += (_, _) => Overlay.Focus();
        Video.SizeChanged += (_, _) => { if (!_nudging) { _surfaceTimer.Stop(); _surfaceTimer.Start(); } };
        _surfaceTimer.Tick += (_, _) => { _surfaceTimer.Stop(); RefreshVideoSurface(); };
        _vm.Opened += RecordIptvPlay;
        var guideTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        guideTimer.Tick += (_, _) => RefreshGuides();
        Loaded += (_, _) => { guideTimer.Start(); RefreshGuides(); };
        Closed += (_, _) => guideTimer.Stop();
        Closing += (_, e) =>
        {
            if (_recorder?.Busy == true && MessageBox.Show(this, "A recording is running. Stop it and close VEXORA?", "VEXORA",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
            else if (_recorder?.Busy != true && _epg?.Recordings?.Upcoming > 0 && MessageBox.Show(this,
                    "You have scheduled recordings. They will not record while VEXORA is closed. Close anyway?", "VEXORA",
                    MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
            if (_conversions.Queue.IsBusy && MessageBox.Show(this,
                    "A conversion is running. Closing VEXORA will interrupt it; you can retry it next time. Pending jobs are kept.\n\nClose anyway?",
                    "VEXORA", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _conversions.Queue.Shutdown(TimeSpan.FromSeconds(10));   // stops FFmpeg and saves the final state
            _vm.SavePosition();                   // while the player is still alive
            _prefWin?.Close();                    // lets Preferences store its own size first
            _iptvWin?.Close();
            _recordingsWin?.Close();
            _convertWin?.Close();
            _queueWin?.Close();
            _epgWin?.Close();
            StopReminders();                      // also closes the pop-up, which would otherwise keep the app running
            _shotWin?.Close();                    // saves unsaved screenshot details and stops its background work
            CloseMiniForExit();
            CaptureSession();
        };
        Closed += (_, _) =>
        {
            _settings.Changed -= OnSettingsChanged;
            _mgr.Flush(); _av.Flush(); _video.Flush(); _vm.Shutdown(); _lib.Shutdown(); _lib.FlushCache();
            _settings.Flush();                    // one last, serialised write of everything
            _epg?.Recordings?.Dispose();
            _recorder?.Dispose();                 // before the shared LibVLC goes away
            _recordings?.Dispose();               // after the recorder, so the final file size is saved
            StopVisualizer();                     // its player must go before the shared LibVLC
            StopSeekPreview();
            Video.MediaPlayer = null; _player.Dispose(); Video.Dispose();
            _mini?.CloseForExit();                // after the video view, wherever it was hosted
        };
    }

    // ---------------------------------------------------------------- window, session, scale
    private void ApplyWindowState()
    {
        var g = _settings.Current.General;
        var w = _settings.Current.Session.Window;
        if (g.RememberWindowBounds && w != null && w.IsValid())
        {
            double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
            Width = Math.Clamp(w.Width, MinWidth, Math.Max(MinWidth, vw));
            Height = Math.Clamp(w.Height, MinHeight, Math.Max(MinHeight, vh));
            // Only reuse the position if the title bar would still be reachable (a monitor may have been unplugged).
            bool reachable = w.Left + Width > vl + 120 && w.Left < vl + vw - 120 && w.Top >= vt - 10 && w.Top < vt + vh - 80;
            if (reachable) { WindowStartupLocation = WindowStartupLocation.Manual; Left = w.Left; Top = w.Top; }
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (w.Maximized) WindowState = WindowState.Maximized;
        }
        if (g.StartMaximized) WindowState = WindowState.Maximized;
    }

    private void CaptureSession()
    {
        var ses = _settings.Current.Session;
        ses.PanelVisible = _vm.ShowPlaylist;
        ses.PanelTab = Math.Max(0, Tabs.SelectedIndex);
        if (!_settings.Current.General.RememberWindowBounds) { ses.Window = null; return; }
        bool fullscreen = WindowStyle == WindowStyle.None;
        Rect b = WindowState == WindowState.Normal && !fullscreen ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        bool max = fullscreen ? _prevState == WindowState.Maximized : WindowState == WindowState.Maximized;
        var snap = new WindowBounds { Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height, Maximized = max };
        if (snap.IsValid()) ses.Window = snap;
    }

    private void RestoreSession()
    {
        var s = _settings.Current;
        if (s.General.RestoreLastSection)
        {
            _vm.ShowPlaylist = s.Session.PanelVisible;
            Tabs.SelectedIndex = Math.Clamp(s.Session.PanelTab, 0, Tabs.Items.Count - 1);
        }
        if (s.General.StartupBehavior == GeneralSettings.StartRestore && s.General.RememberLastMedia && s.Session.LastMediaPath is { } last)
        {
            // Never a pop-up at startup: a missing file is just reported in the status bar.
            if (!_vm.Prepare(last)) _vm.Status = "Last media is no longer available: " + Path.GetFileName(last);
        }
    }

    private void ApplyScale()
    {
        double f = _settings.Current.Appearance.UiScale / 100.0;
        // Only the toolbar, control bar and side panel are scaled. The video surface (LibVLC draws into its own window) is left alone.
        foreach (var el in new FrameworkElement[] { Bar, BottomBar, SidePanel })
            el.LayoutTransform = Math.Abs(f - 1) < 0.001 ? Transform.Identity : new ScaleTransform(f, f);
    }

    private void Fade()
    {
        foreach (var el in new UIElement[] { Bar, BottomBar, SidePanel })
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
    }

    private Window DialogOwner => _prefWin ?? (Window)this;

    private void OnSettingsChanged(string section)
    {
        bool all = section == SettingsService.All;
        if (all || section == "Shortcuts") RebuildShortcuts();
        if (all || section == "Appearance") { ApplyScale(); if (Fades) Fade(); }
        if (all || section == "General") SyncStartup(interactive: true);
        if (all) { _av.ReloadFromSettings(); _video.ReloadFromSettings(); _mixWin?.Refresh(); }
    }

    /// <summary>Makes the Windows startup entry match the setting. Turning the option off always removes the entry, so nothing is left running or registered.</summary>
    private void SyncStartup(bool interactive)
    {
        if (_syncingStartup) return;
        _syncingStartup = true;
        try
        {
            bool want = _settings.Current.General.StartWithWindows;
            if (!want && !StartupRegistration.IsRegistered()) return;
            if (StartupRegistration.Apply(want, out var error)) return;
            if (!interactive) { _vm.Status = "Start with Windows: " + error; return; }
            _settings.Current.General.StartWithWindows = false;      // never show it as on when Windows has no entry for it
            _settings.Notify("General");
            MessageBox.Show(DialogOwner, error, "Start with Windows", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { _syncingStartup = false; }
    }

    /// <summary>The resume prompt. Cancel (button, Escape or closing) returns Cancel: the caller then changes nothing.</summary>
    private ResumePromptResult AskResume(ResumePromptInfo info)
    {
        ShowMainForDialog();
        var w = new ResumeDialog(info) { Owner = DialogOwner };
        w.ShowDialog();
        return w.Choice;
    }

    /// <summary>Writes everything that matters right now: used when Windows is ending the session.</summary>
    public void SaveBeforeExit()
    {
        _vm.SavePosition(CheckpointReason.Lifecycle);
        if (_miniActive) _mini?.SaveBounds();
        CaptureSession();
        _settings.Flush();
    }

    // ---------------------------------------------------------------- shortcut hints
    private void RebuildShortcuts()
    {
        _keys.Rebuild(_settings.Current.Shortcuts);
        SetHints(MainMenu.Items);
        PlayBtn.ToolTip = Hint("Play / Pause", "PlayPause");
        BmBtn.ToolTip = Hint("Add bookmark", "AddBookmark");
        SubBtn.ToolTip = Hint("Subtitles on / off", "ToggleSubtitles");
        FsBtn.ToolTip = Hint("Fullscreen", "Fullscreen");
        ShotBtn.ToolTip = Hint("Capture screenshot", "CaptureScreenshot");
    }

    private void SetHints(ItemCollection items)
    {
        foreach (var o in items)
        {
            if (o is not MenuItem mi) continue;
            if (mi.Tag is string id && ShortcutActions.Find(id) != null) mi.InputGestureText = ShortcutGesture.Display(_settings.Current.Shortcuts.Get(id));
            if (mi.HasItems) SetHints(mi.Items);
        }
    }

    private string Hint(string text, string id)
    {
        var g = ShortcutGesture.Display(_settings.Current.Shortcuts.Get(id));
        return g.Length == 0 ? text : $"{text} ({g})";
    }

    // ---------------------------------------------------------------- library and recent
    private void ShowLibrary(object s, RoutedEventArgs e) { _vm.ShowPlaylist = true; Tabs.SelectedIndex = 1; }
    /// <summary>The top Library button: opens the library panel, or closes it when the library is already showing.</summary>
    private void ToggleLibrary(object s, RoutedEventArgs e)
    {
        if (_vm.ShowPlaylist && Tabs.SelectedIndex == 1) _vm.ShowPlaylist = false;
        else ShowLibrary(s, e);
    }
    private string _dataDirectory = "";
    private MoviesTvWindow? _moviesTv;
    private void ShowMoviesTv(object s, RoutedEventArgs e)
    {
        if (_mgr.Smart is not { } smart) return;
        _moviesTv = new MoviesTvWindow(smart.Rows, _dataDirectory, path => _vm.PlayPath(path),
            path => _settings.Current.Session.FindResume(path) is { Completed: false } r ? r.Position : 0,
            row => _lib.ToggleFavoriteAsync(new[] { row }), LowEndOn) { Owner = this };
        Action<IReadOnlyList<LibraryRow>> changed = rows => _moviesTv?.Update(rows);
        _lib.RowsPublished += changed;
        _moviesTv.ShowDialog();
        _lib.RowsPublished -= changed;
        smart.TitlesChanged();
        _moviesTv = null;
    }
    private void ShowRecent(object s, RoutedEventArgs e) { _vm.ShowPlaylist = true; Tabs.SelectedIndex = 2; }
    private void ShowContinue(object s, RoutedEventArgs e) { _vm.ShowPlaylist = true; Tabs.SelectedItem = ContinueTab; }

    // ---------------------------------------------------------------- Phase 3C: Continue Watching
    private void TabsChanged(object s, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;              // selection changes of lists inside the tabs bubble up to here
        if (ReferenceEquals(Tabs.SelectedItem, ContinueTab)) _cw.RefreshAvailability();
    }
    private static ContinueItem? CwItem(object s) => (s as FrameworkElement)?.DataContext as ContinueItem;

    /// <summary>True when the file exists. Otherwise explains it and offers to drop the saved position (the app never crashes on a missing file).</summary>
    private bool EnsureAvailable(ContinueItem item)
    {
        if (File.Exists(item.Path)) return true;
        var r = MessageBox.Show(DialogOwner, $"This file is no longer available:\n{item.Path}\n\nRemove its saved position from Continue Watching?\nNothing else is deleted.",
            "File not found", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r == MessageBoxResult.Yes) _cw.Remove(item);
        return false;
    }
    private void CwResume(object s, RoutedEventArgs e) { if (CwItem(s) is { } i && EnsureAvailable(i)) _cw.Resume(i); }
    private void CwStartOver(object s, RoutedEventArgs e) { if (CwItem(s) is { } i && EnsureAvailable(i)) _cw.StartOver(i); }
    private void CwRemove(object s, RoutedEventArgs e) { if (CwItem(s) is { } i) _cw.Remove(i); }
    private void CwFinish(object s, RoutedEventArgs e) { if (CwItem(s) is { } i) _cw.MarkFinished(i); }
    private void ContinueCtx(object s, RoutedEventArgs e)
    {
        if (ContinueList.SelectedItem is not ContinueItem i) return;
        switch ((string)((FrameworkElement)s).Tag)
        {
            case "resume": if (EnsureAvailable(i)) _cw.Resume(i); break;
            case "startover": if (EnsureAvailable(i)) _cw.StartOver(i); break;
            case "remove": _cw.Remove(i); break;
            case "finish": _cw.MarkFinished(i); break;
            case "info": OpenMediaInformation(i.Path); break;      // read-only: works for a file that is currently missing, too
        }
    }
    private void ContinueDouble(object s, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && !ReferenceEquals(d, ContinueList); d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ButtonBase) return;                                   // the small buttons handle their own clicks
        if (ContinueList.SelectedItem is ContinueItem i && EnsureAvailable(i)) _cw.Resume(i);
    }
    private void ContinueKey(object s, KeyEventArgs e)
    {
        if (ContinueList.SelectedItem is not ContinueItem i) return;
        if (e.Key == Key.Enter) { if (EnsureAvailable(i)) _cw.Resume(i); e.Handled = true; }
        else if (e.Key == Key.Delete) { _cw.Remove(i); e.Handled = true; }
    }
    private void ClearContinue(object s, RoutedEventArgs e)
    {
        int n = _vm.ResumeRecordCount;
        if (n == 0) return;
        if (MessageBox.Show(this, $"Forget all {n} saved resume position{(n == 1 ? "" : "s")}?\nYour media files, bookmarks, playlists and history are not touched.", "Clear resume positions", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _vm.ClearResumePoints();
    }
    private async void AddLibraryFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) await _lib.AddFolderAsync(d.FolderName);
    }
    private void PlayPath(string path)
    {
        bool network = MediaSource.IsNetwork(path);
        if (!network && !File.Exists(path)) { _vm.Status = "File not found: " + Path.GetFileName(path); return; }
        int i = _vm.Playlist.ToList().FindIndex(m => MediaSource.Same(m.Path, path));
        if (i >= 0) _vm.Start(i, resume: true); else if (network) _vm.OpenStream(path, null); else _vm.Add(new[] { path });
    }
    private void LibPlay(object s, MouseButtonEventArgs e)
    {
        var lb = (ListBox)s;
        if (ItemAt(lb, e.OriginalSource)?.Content is LibraryEntry { Row: { } r }) PlayPath(r.Path);   // only a double-click on an item plays
    }

    // ---------------------------------------------------------------- library (Phase 4A)
    private ListBox ActiveLibList => _lib.ViewMode == 1 ? LibGrid : LibList;
    private HashSet<string> _libKeep = new(StringComparer.OrdinalIgnoreCase);
    private double _libScroll;
    private bool _libRestoring;

    private List<LibraryRow> SelectedLibRows() => ActiveLibList.SelectedItems.OfType<LibraryEntry>().Where(e => e.Row != null).Select(e => e.Row!).ToList();

    private void LibSelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_libRestoring || !ReferenceEquals(s, ActiveLibList)) return;
        var rows = SelectedLibRows();
        _libKeep = rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _lib.SetSelection(rows);
    }

    private static ScrollViewer? FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) if (FindScroll(VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    private void LibViewUpdating() { _libScroll = FindScroll(ActiveLibList)?.VerticalOffset ?? 0; _libRestoring = true; }
    private void LibViewUpdated()
    {
        // The lists were just replaced: put the selection and scroll position back so edits and rescans never make the list jump.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            RestoreLibSelection();
            FindScroll(ActiveLibList)?.ScrollToVerticalOffset(_libScroll);
        }), DispatcherPriority.Loaded);
    }

    private void RestoreLibSelection()
    {
        var lb = ActiveLibList;
        _libRestoring = true;
        try
        {
            lb.UnselectAll();
            if (_libKeep.Count > 0)
                foreach (var en in lb.Items.OfType<LibraryEntry>())
                    if (en.Row != null && _libKeep.Contains(en.Row.Path)) lb.SelectedItems.Add(en);
        }
        finally { _libRestoring = false; }
        _lib.SetSelection(SelectedLibRows());
    }

    private void LibKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (SelectedLibRows().FirstOrDefault() is { } r) { PlayPath(r.Path); e.Handled = true; }
    }

    private void SetLibList(object s, RoutedEventArgs e) => _lib.ViewMode = 0;
    private void SetLibGrid(object s, RoutedEventArgs e) => _lib.ViewMode = 1;
    private void ToggleLibDetails(object s, RoutedEventArgs e) => _lib.ShowDetails = !_lib.ShowDetails;

    private void LibMore(object s, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)s, Placement = PlacementMode.Bottom };
        var restore = new MenuItem { Header = _lib.RemovedCount > 0 ? $"Restore removed items ({_lib.RemovedCount:N0})" : "Restore removed items", IsEnabled = _lib.RemovedCount > 0 };
        restore.Click += (_, _) => _ = _lib.RestoreRemovedAsync();
        var missing = new MenuItem { Header = _lib.MissingCount > 0 ? $"Remove missing files from library ({_lib.MissingCount:N0})" : "Remove missing files from library", IsEnabled = _lib.MissingCount > 0 };
        missing.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"Remove {_lib.MissingCount:N0} missing file(s) from the library?\nNothing is deleted. Favorites and tags are kept, and you can restore them from this menu.", "Remove missing files", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                _ = _lib.RemoveMissingAsync();
        };
        menu.Items.Add(restore); menu.Items.Add(missing);
        menu.IsOpen = true;
    }

    private void LibMenuOpened(object s, RoutedEventArgs e)
    {
        var menu = (ContextMenu)s;
        var rows = SelectedLibRows();
        bool any = rows.Count > 0, one = rows.Count == 1;
        foreach (var mi in menu.Items.OfType<MenuItem>())
        {
            mi.IsEnabled = any;
            switch (mi.Tag as string)
            {
                case "lib|fav": mi.Header = any && rows.All(r => r.Favorite) ? "Remove from Favorites" : "Add to Favorites"; break;
                case "lib|tags": mi.Header = one ? "Edit Tags..." : "Add Tags to Selection..."; break;
                case "lib|title": case "lib|details": case "lib|info": case "lib|reveal": mi.IsEnabled = one; break;
                case "lib|resettitle": mi.IsEnabled = one && rows[0].TitleOverride != null; break;
            }
        }
    }

    /// <summary>A small text dialog that, unlike Prompt, accepts an empty answer (null means cancelled).</summary>
    private string? AskText(string title, string label, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 12), MinWidth = 320 };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 70, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 70 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 });
        panel.Children.Add(box); panel.Children.Add(row);
        var w = new Window { Title = title, Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private void LibContext(string action)
    {
        var rows = SelectedLibRows();
        if (rows.Count == 0) return;
        var first = rows[0];
        var paths = rows.Select(r => r.Path).ToList();
        switch (action)
        {
            case "play": PlayPath(first.Path); break;
            case "add": _mgr.AddPaths(paths); break;
            case "next": foreach (var p in Enumerable.Reverse(paths)) _mgr.QueueNext(p); break;     // reversed so the first selected plays first
            case "queue": foreach (var p in paths) _mgr.Enqueue(p); break;
            case "fav": _ = _lib.ToggleFavoriteAsync(rows); break;
            case "tags":
                if (rows.Count == 1)
                {
                    if (AskText("Edit tags", "Tags for this file, separated by commas. Leave empty to remove all tags.", first.TagsText) is { } t) _ = _lib.SetTagsAsync(first.Path, LibraryRules.ParseTags(t));
                }
                else if (AskText("Add tags", $"Tags to add to {rows.Count:N0} files, separated by commas.", "") is { } add && add.Length > 0)
                    _ = _lib.ChangeTagsAsync(paths, LibraryRules.ParseTags(add), Array.Empty<string>());
                break;
            case "untag":
                if (AskText("Remove tags", $"Tags to remove from {(rows.Count == 1 ? "this file" : rows.Count.ToString("N0") + " files")}, separated by commas.", "") is { } rm && rm.Length > 0)
                    _ = _lib.ChangeTagsAsync(paths, Array.Empty<string>(), LibraryRules.ParseTags(rm));
                break;
            case "title":
                if (AskText("Display title", "Shown in VEXORA only. The file on disk is not renamed. Leave empty to use the file name.", first.TitleOverride ?? first.DisplayTitle) is { } title) _ = _lib.SetTitleAsync(first.Path, title);
                break;
            case "resettitle": _ = _lib.SetTitleAsync(first.Path, null); break;
            case "details": _lib.ShowDetails = true; _vm.ShowPlaylist = true; Tabs.SelectedIndex = 1; break;
            case "info": OpenMediaInformation(first.Path); break;
            case "reveal":
                try
                {
                    if (File.Exists(first.Path)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{first.Path}\"") { UseShellExecute = true });
                    else if (Path.GetDirectoryName(first.Path) is { } dir && Directory.Exists(dir)) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });   // file gone: open its folder
                    else _vm.Status = "The file and its folder were not found";
                }
                catch (Exception ex) { _vm.Status = "Could not open File Explorer: " + ex.Message; }
                break;
            case "remove":
                if (MessageBox.Show(this, $"Remove {(rows.Count == 1 ? "this file" : rows.Count.ToString("N0") + " files")} from the library?\nThe files on disk are not deleted or changed. Favorites and tags are kept, and you can restore removed items from the \u22EF menu.", "Remove from library", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    _ = _lib.RemoveFromLibraryAsync(paths);
                break;
        }
    }
    private void RecentPlay(object s, MouseButtonEventArgs e)
    {
        if (((ListBox)s).SelectedItem is not RecentEntry r) return;
        if (File.Exists(r.Path)) { PlayPath(r.Path); return; }
        switch (_settings.Current.Library.MissingFileBehavior)
        {
            case LibrarySettings.MissingStatus:
                _vm.Status = "File not found: " + r.Name;
                break;
            case LibrarySettings.MissingRemove:
                _lib.RemoveRecent(r);
                _vm.Status = "Removed missing file from history: " + r.Name;
                break;
            default:
                if (MessageBox.Show(this, "This file was moved or deleted.\nRemove it from recent history?", "File not found", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _lib.RemoveRecent(r);
                break;
        }
    }
    private void RemoveRecent(object s, RoutedEventArgs e) { if (((FrameworkElement)s).DataContext is RecentEntry r) _lib.RemoveRecent(r); }
    private void RemoveFolder(object s, RoutedEventArgs e) { if (((FrameworkElement)s).DataContext is string f) _ = _lib.RemoveFolderAsync(f); }
    private void ClearRecent(object s, RoutedEventArgs e) => _lib.ClearRecent();
    private void RecentOpened(object s, RoutedEventArgs e)
    {
        RecentMenu.Items.Clear();
        foreach (var r in _lib.Recent.Take(15))
        {
            var path = r.Path;
            var mi = new MenuItem { Header = r.Name.Replace("_", "__") };
            mi.Click += (_, _) => PlayPath(path);
            RecentMenu.Items.Add(mi);
        }
        if (RecentMenu.Items.Count == 0) { RecentMenu.Items.Add(new MenuItem { Header = "(empty)", IsEnabled = false }); return; }
        RecentMenu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear Recent History" };
        clear.Click += ClearRecent;
        RecentMenu.Items.Add(clear);
    }

    // ---------------------------------------------------------------- playlists
    private string? Prompt(string title, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 12), MinWidth = 260 };
        var ok = new Button { Content = "OK", IsDefault = true, Width = 70, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Width = 70 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(box); panel.Children.Add(row);
        var w = new Window { Title = title, Content = panel, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }
    private void NewPlaylist(object s, RoutedEventArgs e) { if (Prompt("New playlist", "My playlist") is { } n) _mgr.NewPlaylist(n); }
    // ---- Smart Playlists ----
    private async Task EditSmartAsync(SmartPlaylist source)
    {
        if (_mgr.Smart is not { } smart) return;
        var w = new SmartPlaylistWindow(source, smart.Rows) { Owner = this };
        if (w.ShowDialog() == true) await smart.SaveAsync(w.Result);
    }
    private async void NewSmart(object s, RoutedEventArgs e)
    {
        if (_mgr.Smart?.CanAdd != true) { _vm.Status = $"You can have up to {SmartRules.MaxPlaylists} Smart Playlists"; return; }
        await EditSmartAsync(new SmartPlaylist { Conditions = { new SmartCondition(SmartField.MediaType, SmartOperator.Is, "Video") } });
    }
    private void SmartMenu(object s, RoutedEventArgs e) { var b = (Button)s; b.ContextMenu.PlacementTarget = b; b.ContextMenu.IsOpen = true; }
    private async void SmartAction(object s, RoutedEventArgs e)
    {
        if (_mgr.Smart is not { } smart) return;
        if (smart.Selected is not { } entry) { _vm.Status = "Choose a Smart Playlist first"; return; }
        switch ((string)((FrameworkElement)s).Tag)
        {
            case "play": smart.PlayAll(); break;
            case "queue": smart.AddToQueue(); break;
            case "edit": await EditSmartAsync(entry.Data); break;
            case "rename": if (Prompt("Rename Smart Playlist", entry.Data.Name) is { } n) { var d = entry.Data.Copy(); d.Name = n; await smart.SaveAsync(d); } break;
            case "duplicate": if (smart.CanAdd) await smart.SaveAsync(entry.Data.Duplicate(entry.Data.Name + " (copy)")); break;
            case "delete":
                if (MessageBox.Show(this, $"Delete Smart Playlist \"{entry.Data.Name}\"?\nYour media files are not deleted.", "Delete Smart Playlist", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    await smart.DeleteAsync(entry);
                break;
        }
    }
    private void LeaveSmart(object s, RoutedEventArgs e) => _mgr.LeaveSmart();

    private void RenamePlaylist(object s, RoutedEventArgs e) { if (!_mgr.IsSmartActive && _mgr.Current != null && Prompt("Rename playlist", _mgr.Current.Data.Name) is { } n) _mgr.Rename(n); }
    private void DeletePlaylist(object s, RoutedEventArgs e)
    {
        if (!_mgr.IsSmartActive && _mgr.Current != null && MessageBox.Show(this, $"Delete playlist \"{_mgr.Current.Data.Name}\"?\nYour media files are not deleted.", "Delete playlist", MessageBoxButton.YesNo) == MessageBoxResult.Yes) _mgr.DeleteCurrent();
    }
    private void AddFiles(object s, RoutedEventArgs e) => _mgr.AddPaths(Pick(Media, true));
    private async void AddFolderToPlaylist(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) != true) return;
        _vm.Status = "Scanning folder...";
        var found = await new MediaScanner().ScanAsync(new[] { d.FolderName }, null, CancellationToken.None, _lib.CurrentScanOptions);
        _mgr.AddPaths(found.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase).Select(i => i.Path));
    }
    private void ImportM3u(object s, RoutedEventArgs e) { foreach (var f in Pick("Playlists|*.m3u;*.m3u8")) _vm.Status = _mgr.Import(f); }
    private void ExportM3u(object s, RoutedEventArgs e)
    {
        if (_mgr.HasNetworkEntries && MessageBox.Show(this,
                "The exported file will contain the full stream addresses, including any passwords or tokens. It is not encrypted.\n\nContinue?",
                "VEXORA", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var d = new SaveFileDialog { Filter = "M3U8 playlist|*.m3u8", FileName = (_mgr.IsSmartActive ? string.Join("_", _mgr.ActiveSmartName.Split(Path.GetInvalidFileNameChars())) : _mgr.Current?.Data.Name) ?? "playlist" };
        if (d.ShowDialog(this) == true) _vm.Status = _mgr.Export(d.FileName);
    }
    private void ClearPlaylist(object s, RoutedEventArgs e)
    {
        if (_vm.Playlist.Count == 0 || _mgr.IsSmartActive) return;
        if (_settings.Current.Playlist.ConfirmClear
            && MessageBox.Show(this, "Remove all tracks from this playlist?\nYour media files are not deleted.", "Clear playlist", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _mgr.Clear();
    }
    private void MoveTracks(object s, RoutedEventArgs e) => _mgr.Move(PlaylistList.SelectedItems.Cast<MediaItem>().ToList(), int.Parse((string)((FrameworkElement)s).Tag));
    private void RemoveTracks(object s, RoutedEventArgs e)
    {
        var sel = PlaylistList.SelectedItems.Cast<MediaItem>().ToList();
        if (sel.Count == 0 || _mgr.IsSmartActive) return;
        if (sel.Count > 1 && _settings.Current.Playlist.ConfirmRemoveMultiple
            && MessageBox.Show(this, $"Remove {sel.Count} tracks from this playlist?\nYour media files are not deleted.", "Remove tracks", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _mgr.Remove(sel);
    }
    private void QueueMove(object s, RoutedEventArgs e) { if (QueueList.SelectedItem is MediaItem m) _mgr.MoveQueue(m, int.Parse((string)((FrameworkElement)s).Tag)); }
    private void QueueRemove(object s, RoutedEventArgs e) { if (QueueList.SelectedItem is MediaItem m) _mgr.RemoveQueued(m); }
    private void QueueClear(object s, RoutedEventArgs e) => _mgr.ClearQueue();
    private void Ctx(object s, RoutedEventArgs e)
    {
        var parts = ((string)((FrameworkElement)s).Tag).Split('|');
        if (parts[0] == "lib") { LibContext(parts[1]); return; }
        string? path = parts[0] switch { "recent" => (RecentList.SelectedItem as RecentEntry)?.Path, _ => (PlaylistList.SelectedItem as MediaItem)?.Path };
        if (path == null) return;
        var item = parts[0] == "recent" ? null : PlaylistList.SelectedItem as MediaItem;   // keeps a stream's title in the queue
        switch (parts[1])
        {
            case "play": PlayPath(path); break;
            case "add": _mgr.AddPaths(new[] { path }); break;
            case "next": _mgr.QueueNext(item ?? new MediaItem(path)); break;
            case "queue": _mgr.Enqueue(item ?? new MediaItem(path)); break;
            case "info": OpenMediaInformation(path); break;
        }
    }
    private static ListBoxItem? ItemAt(ListBox lb, object src) => src is DependencyObject d ? ItemsControl.ContainerFromElement(lb, d) as ListBoxItem : null;
    private void SelectOnRightClick(object s, MouseButtonEventArgs e)
    {
        var lb = (ListBox)s;
        if (ItemAt(lb, e.OriginalSource) is { IsSelected: false } it) { lb.UnselectAll(); it.IsSelected = true; }
    }
    private void DragStart(object s, MouseButtonEventArgs e) { _dragStart = e.GetPosition(null); _dragItem = ItemAt(PlaylistList, e.OriginalSource)?.Content as MediaItem; }
    private void DragMove(object s, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;
        var d = e.GetPosition(null) - _dragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _dragItem; _dragItem = null;
        DragDrop.DoDragDrop(PlaylistList, new DataObject("vexora-track", item), DragDropEffects.Move);
    }
    private void PlaylistDrop(object s, DragEventArgs e)
    {
        if (e.Data.GetData("vexora-track") is MediaItem m) _mgr.MoveTo(m, ItemAt(PlaylistList, e.OriginalSource)?.Content as MediaItem);
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] f) _mgr.AddPaths(f.Where(File.Exists).Concat(f.Where(Directory.Exists).SelectMany(Scan)));
    }

    // ---------------------------------------------------------------- opening media
    private string[] Pick(string filter, bool many = false)
    {
        var d = new OpenFileDialog { Filter = filter, Multiselect = many };
        return d.ShowDialog(this) == true ? d.FileNames : Array.Empty<string>();
    }
    private void OpenFile(object s, RoutedEventArgs e) => _vm.Add(Pick(Media));
    private void OpenFiles(object s, RoutedEventArgs e) => _vm.Add(Pick(Media, true));
    private void OpenNetworkStream(object s, RoutedEventArgs e)
    {
        var w = new NetworkStreamDialog { Owner = this };
        if (w.ShowDialog() == true)
        {
            if (w.AddOnly) _mgr.AddStream(w.Url, w.StreamTitle); else _vm.OpenStream(w.Url, w.StreamTitle);
        }
        Overlay.Focus();
    }
    private void OpenFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) _vm.Add(Scan(d.FolderName));
    }
    private static IEnumerable<string> Scan(string dir)
    {
        var types = Media.Split('|')[1].Replace("*", "").Split(';');
        return Directory.EnumerateFiles(dir).Where(f => types.Contains(Path.GetExtension(f).ToLowerInvariant())).Order();
    }
    private void Dropped(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        _vm.Add(paths.Where(File.Exists).Concat(paths.Where(Directory.Exists).SelectMany(Scan)));
    }
    private void Subtitle(object s, RoutedEventArgs e)
    {
        foreach (var f in Pick("Subtitles|*.srt;*.ass;*.ssa;*.vtt;*.sub;*.idx;*.smi;*.sup|All files|*.*")) _av.AddSubtitleFile(f);
    }
    private void Snapshot(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Filter = "PNG|*.png", FileName = "vexora-snapshot.png" };
        if (d.ShowDialog(this) == true) _vm.Snapshot(d.FileName);
    }

    private bool HasVideoOutput() { try { return _player.Native.VoutCount > 0 || _player.Native.VideoTrackCount > 0; } catch { return false; } }

    // The camera button is only enabled while there is video to capture. One cheap check per second; never blocks the playback controls.
    private bool LowEndOn => LowEnd.Active(_settings.Current.Playback.LowEndMode);
    private bool Fades => _settings.Current.Appearance.SmoothTransitions && !LowEndOn;

    private readonly DispatcherTimer _shotBtnTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private void StartShotButtonWatch()
    {
        _shotBtnTimer.Tick += (_, _) => ShotBtn.IsEnabled = HasVideoOutput();
        _shotBtnTimer.Start();
        ShotBtn.IsEnabled = false;
    }

    private bool _capturing;
    /// <summary>Managed capture: saves a uniquely named PNG in the screenshot folder and registers it. Playback is never touched.</summary>
    private async void CaptureScreenshot(object? s, RoutedEventArgs? e) => await CaptureScreenshotAsync();
    private async Task CaptureScreenshotAsync()
    {
        if (_capturing) { _vm.Status = "Screenshot already in progress"; return; }
        _capturing = true;
        try
        {
            var source = new PlayerSnapshotSource(_player, HasVideoOutput);
            var stream = _vm.PlayingStreamUrl;
            var r = await _shots.CaptureAsync(source, _vm.PlayingPath ?? stream, streamTitle: stream == null ? null : _vm.Selected?.Name ?? "stream");
            _vm.Status = r.Message;
            if (!r.Success && r.Failure is not (CaptureFailure.NoMedia or CaptureFailure.NoVideo or CaptureFailure.Canceled))
                MessageBox.Show(DialogOwner, r.Message, "Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _capturing = false; }
    }
    private IptvStore Iptv => _iptvStore ??= new IptvStore(_settings.DataDirectory);

    private EpgContext? _epg; private EpgGuideWindow? _epgWin;
    private EpgContext Epg => _epg ??= new EpgContext(new EpgStore(_settings.DataDirectory), Iptv);

    private readonly ConversionHost _conversions;     // lives as long as the main window, not the queue window
    private ConvertWindow? _convertWin;
    private ConversionQueueWindow? _queueWin;

    private void ShowConversionQueue(object s, RoutedEventArgs e) => OpenConversionQueue();

    public void OpenConversionQueue()
    {
        if (_queueWin == null)
        {
            _queueWin = new ConversionQueueWindow(_conversions) { Owner = this };
            _queueWin.Closed += (_, _) => _queueWin = null;
            _queueWin.Show();
        }
        else if (_queueWin.WindowState == WindowState.Minimized) _queueWin.WindowState = WindowState.Normal;
        _queueWin.Activate();
    }

    private void ShowConvert(object s, RoutedEventArgs e)
    {
        if (_convertWin == null)
        {
            var current = _vm.PlayingPath ?? _vm.Selected?.Path;
            _convertWin = new ConvertWindow(_conversions, OpenConversionQueue, MediaSource.IsNetwork(current) ? null : current) { Owner = this };
            _convertWin.Closed += (_, _) => _convertWin = null;
            _convertWin.Show();
        }
        else if (_convertWin.WindowState == WindowState.Minimized) _convertWin.WindowState = WindowState.Normal;
        _convertWin.Activate();
    }

    private BurnSubtitlesWindow? _burnWin;

    private void ShowBurnSubtitles(object s, RoutedEventArgs e)
    {
        if (_burnWin == null)
        {
            var current = _vm.PlayingPath ?? _vm.Selected?.Path;
            _burnWin = new BurnSubtitlesWindow(_conversions, OpenConversionQueue, MediaSource.IsNetwork(current) ? null : current) { Owner = this };
            _burnWin.Closed += (_, _) => _burnWin = null;
            _burnWin.Show();
        }
        else if (_burnWin.WindowState == WindowState.Minimized) _burnWin.WindowState = WindowState.Normal;
        _burnWin.Activate();
    }

    private void ShowRemux(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new RemuxWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowClip(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        var window = new ClipWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this };
        window.ShowDialog();
        if (window.Added > 0) OpenConversionQueue();
    }

    private void ShowMetadata(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new MetadataWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowChapterEditor(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        // Seeks only when this very file is already loaded, so nothing new starts playing.
        bool Jump(string path, long ms) => _vm.HasLoadedMedia && BookmarkRules.SamePath(_vm.PlayingPath, path) && _vm.SeekToMs(ms);
        if (new ChapterEditorWindow(_conversions, MediaSource.IsNetwork(current) ? null : current, Jump) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowSubtitleTracks(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new SubtitleTracksWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowBatchSubtitles(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new SubtitleBatchWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowBatchMetadata(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new MetadataBatchWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowBatchArtwork(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new ArtworkBatchWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowBatchChapters(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new ChapterBatchWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private void ShowArtwork(object s, RoutedEventArgs e)
    {
        var current = _vm.PlayingPath ?? _vm.Selected?.Path;
        if (new ArtworkWindow(_conversions, MediaSource.IsNetwork(current) ? null : current) { Owner = this }.ShowDialog() == true) OpenConversionQueue();
    }

    private RecordingLibraryService? _recordings; private RecordingsWindow? _recordingsWin;

    private void ShowRecordings(object s, RoutedEventArgs e)
    {
        if (_recordings == null) return;
        if (_recordingsWin == null)
        {
            _recordingsWin = new RecordingsWindow(_recordings, _vm) { Owner = this };
            _recordingsWin.Closed += (_, _) => _recordingsWin = null;
            _recordingsWin.Show();
        }
        else if (_recordingsWin.WindowState == WindowState.Minimized) _recordingsWin.WindowState = WindowState.Normal;
        _recordingsWin.Activate();
    }

    private void ShowTvGuide(object s, RoutedEventArgs e) => OpenTvGuide();

    private EpgGuideWindow OpenTvGuide()
    {
        if (_epgWin == null)
        {
            _epgWin = new EpgGuideWindow(Epg, _vm) { Owner = this };
            _epgWin.Closed += (_, _) => _epgWin = null;
            _epgWin.Show();
        }
        else if (_epgWin.WindowState == WindowState.Minimized) _epgWin.WindowState = WindowState.Normal;
        _epgWin.Activate();
        return _epgWin;
    }

    /// <summary>Opt-in scheduled refreshes and changed local guide files. Does nothing without configured sources.</summary>
    private async void RefreshGuides()
    {
        try { if (Directory.Exists(Path.Combine(_settings.DataDirectory, "epg"))) await Epg.Store.RefreshDueAsync(DateTime.UtcNow); }
        catch (Exception) { /* each source records its own result */ }
    }

    private void ShowIptvManager(object s, RoutedEventArgs e)
    {
        if (_iptvWin == null)
        {
            _iptvWin = new IptvManagerWindow(new IptvManagerViewModel(Iptv), _vm, _mgr, Epg, OpenTvGuide) { Owner = this };
            _iptvWin.Closed += (_, _) => _iptvWin = null;
            _iptvWin.AttachRecorder(Recorder);
            _iptvWin.Show();
        }
        else if (_iptvWin.WindowState == WindowState.Minimized) _iptvWin.WindowState = WindowState.Normal;
        _iptvWin.Activate();
    }

    /// <summary>Feeds "Recently Played", however the channel was started (manager, playlist or queue).</summary>
    private async void RecordIptvPlay(string source)
    {
        try
        {
            bool changed = await Iptv.UpdateAsync(c => { c.MarkPlayed(source, DateTime.UtcNow); return c.Dirty; });
            if (changed && _iptvWin != null) await _iptvWin.ReloadAsync();
        }
        catch { /* history is optional and must never interrupt playback */ }
    }

    /// <summary>Opens (or brings forward) the Screenshot Manager. Opening it changes nothing about playback.</summary>
    private void ShowScreenshotManager(object? s, RoutedEventArgs? e)
    {
        if (_shotWin == null)
        {
            var vm = new ScreenshotManagerViewModel(_shotStore, _thumbs, () => _vm.PlayingPath);
            _shotWin = new ScreenshotManagerWindow(vm, Fades, OpenScreenshotSource) { Owner = this };
            _shotWin.Closed += (_, _) => { _shotWin = null; _thumbs.Clear(); };
            _shotWin.Show();
        }
        else if (_shotWin.WindowState == WindowState.Minimized) _shotWin.WindowState = WindowState.Normal;
        _shotWin.Activate();
    }

    /// <summary>"Open source media" / "Open source at screenshot time" from the manager. Uses the normal open path, so resume rules and bookmarks stay untouched.</summary>
    private void OpenScreenshotSource(ScreenshotRecord rec, bool atTime)
    {
        var src = rec.SourcePath;
        if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) { _vm.Status = "The source video is not available"; return; }
        if (atTime && rec.TimestampMs is { } ms) _vm.OpenPathAt(src, ms);
        else _vm.OpenPath(src, ResumeIntent.Policy);                      // the usual resume question / behaviour from Preferences
    }

    private void OpenScreenshotFolder(object s, RoutedEventArgs e)
    {
        try
        {
            var dir = _shotStore.CaptureFolder;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(DialogOwner, "Could not open the screenshot folder: " + ex.Message, "Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // ---------------------------------------------------------------- fullscreen and keys
    private void Fullscreen(object s, RoutedEventArgs e) => ToggleFullscreen();
    private WindowState _prevState;
    private void ToggleFullscreen()
    {
        bool enter = WindowStyle != WindowStyle.None;
        if (enter) _prevState = WindowState;
        WindowState = WindowState.Normal;
        WindowStyle = enter ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = enter ? ResizeMode.NoResize : ResizeMode.CanResize;
        Bar.Visibility = enter ? Visibility.Collapsed : Visibility.Visible;
        ShowControlBar();                                  // the idle time starts afresh in both directions
        WindowState = enter ? WindowState.Maximized : _prevState;
        Overlay.Focus();                                   // Esc and F must work straight away in both directions
        _surfaceTimer.Stop(); _surfaceTimer.Start();       // repaint the video area once the new size has settled
    }
    private void VideoClick(object s, MouseButtonEventArgs e)
    {
        Overlay.Focus(); Keyboard.Focus(Overlay);          // keyboard shortcuts keep working after a click on the video
        if (_miniActive) { MiniVideoDown(e); return; }
        // The first click of a double-click has already paused, so the second one undoes it before going full screen.
        if (e.ClickCount <= 2 && _settings.Current.Playback.ClickToPause && _vm.HasLoadedMedia && AudioStage.Visibility != Visibility.Visible)
            _vm.PlayPauseCommand.Execute(null);
        if (e.ClickCount == 2) ToggleFullscreen();
    }

    // ---- video surface repair ----
    // LibVLC draws into a native window hosted inside WPF. After a fullscreen switch, a resize or the playlist panel opening or closing,
    // that window can lag behind by a frame and leave stale black or grey patches. Resizing the host by one pixel and back makes
    // Windows resize and repaint the native window to exactly the available area. Only the video area is touched, never playback.
    private readonly DispatcherTimer _surfaceTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private bool _nudging;
    private void RefreshVideoSurface()
    {
        if (!Video.IsLoaded || Video.ActualWidth < 8 || Video.ActualHeight < 8 || _nudging) return;
        _nudging = true;
        Video.Width = Video.ActualWidth - 1;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            Video.ClearValue(WidthProperty);
            Video.UpdateLayout();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _nudging = false));
        }));
    }
    private void PlaySelected(object s, MouseButtonEventArgs e)
    {
        if (PlaylistList.SelectedItem is MediaItem item) _vm.Start(_vm.Playlist.IndexOf(item), resume: true);
    }

    private void Keys(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase) return;                       // typing in a text box never triggers a shortcut
        if (e.Key == Key.Escape && _miniActive) { ToggleMiniPlayer(); e.Handled = true; return; }
        if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) { ToggleFullscreen(); e.Handled = true; return; }
        // Only the numpad 0 goes back to the start (it sends Insert when Num Lock is off).
        if (Keyboard.Modifiers == ModifierKeys.None && (e.Key == Key.NumPad0 || (e.Key == Key.Insert && !Keyboard.IsKeyToggled(Key.NumLock))))
        { _vm.SeekFraction(0); e.Handled = true; return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_keys.TryGet(key, Keyboard.Modifiers, out var id) && Run(id)) { e.Handled = true; return; }
        if (key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { _mgr.Undo(); e.Handled = true; }
    }

    private bool Run(string id)
    {
        if (_miniActive)
        {
            if (id == "Fullscreen") { _ = MiniFullscreenAsync(); return true; }
            if (id == "ToggleControls") return true;                       // the mini player hides its own controls
            if (id is "OpenFile" or "OpenPreferences" or "VideoEffects" or "JumpToTime" or "ShowBookmarks" or "ScreenshotManager" or "MediaInformation") ShowMainForDialog();
        }
        switch (id)
        {
            case "MediaInformation": OpenMediaInformation(); break;
            case "CaptureScreenshot": _ = CaptureScreenshotAsync(); break;
            case "ScreenshotManager": ShowScreenshotManager(null, null); break;
            case "PlayPause": _vm.PlayPauseCommand.Execute(null); break;
            case "Stop": _vm.StopCommand.Execute(null); break;
            case "Next": _vm.NextCommand.Execute(null); break;
            case "Previous": _vm.PreviousCommand.Execute(null); break;
            case "SeekForward": _vm.SeekForwardCommand.Execute(null); break;
            case "SeekBackward": _vm.SeekBackwardCommand.Execute(null); break;
            case "SeekForwardShort": _vm.SeekForwardShortCommand.Execute(null); break;
            case "SeekBackwardShort": _vm.SeekBackwardShortCommand.Execute(null); break;
            case "VolumeUp": _vm.VolumeStepCommand.Execute("5"); break;
            case "VolumeDown": _vm.VolumeStepCommand.Execute("-5"); break;
            case "Mute": _vm.MuteCommand.Execute(null); break;
            case "NextAudio": _av.CycleAudio(); break;
            case "AudioDelayDown": _av.AdjustAudioDelay(-50); break;
            case "AudioDelayUp": _av.AdjustAudioDelay(50); break;
            case "Fullscreen": ToggleFullscreen(); break;
            case "ToggleControls": ToggleControlBar(); break;
            case "ToggleSubtitles": _vm.ToggleSubtitlesCommand.Execute(null); break;
            case "NextSubtitle": _av.CycleSubtitle(); break;
            case "SubDelayDown": _av.AdjustSubtitleDelay(-50); break;
            case "SubDelayUp": _av.AdjustSubtitleDelay(50); break;
            case "ResetSync": _av.ResetSync(); break;
            case "OpenFile": _vm.Add(Pick(Media)); break;
            case "OpenPreferences": OpenPreferences(); break;
            case "VideoEffects": OpenVideoEffects(); break;
            case "JumpToTime": OpenJumpToTime(); break;
            case "PrevChapter": _chapters.Previous(); break;
            case "NextChapter": _chapters.Next(); break;
            case "AddBookmark": _bookmarks.Add(null, null); break;
            case "PrevBookmark": _bookmarks.Previous(); break;
            case "NextBookmark": _bookmarks.Next(); break;
            case "ShowBookmarks": OpenBookmarks(); break;
            case "SpeedUp": _vm.StepSpeed(1); break;
            case "SpeedDown": _vm.StepSpeed(-1); break;
            case "SpeedNormal": _vm.StepSpeed(0); break;
            case "SeekForwardLong": _vm.SeekBy(60); break;
            case "SeekBackwardLong": _vm.SeekBy(-60); break;
            case "NextFrame": _vm.StepFrame(); break;
            case "ShowPosition": _vm.Status = _vm.Clock; break;
            case "Shuffle": _mgr.ToggleShuffleCommand.Execute(null); _vm.Status = _mgr.Shuffle ? "Shuffle on" : "Shuffle off"; break;
            case "Repeat": _mgr.CycleRepeatCommand.Execute(null); _vm.Status = _mgr.Repeat switch { 1 => "Repeat all", 2 => "Repeat one", _ => "Repeat off" }; break;
            case "NextAudioDevice": NextAudioDevice(); break;
            case "PrevSubtitle": PreviousSubtitle(); break;
            case "CycleAspect":
                _video.SetAspect(After(VideoOptions.AspectChoices.Select(c => c.Value).ToList(), _video.CurrentAspect));
                _vm.Status = "Aspect ratio: " + _video.AspectText; break;
            case "CycleCrop":
                _video.SetCrop(After(VideoOptions.CropChoices.Select(c => c.Value).ToList(), _video.CurrentCrop));
                _vm.Status = "Crop: " + _video.CropText; break;
            case "CycleZoom":
                _video.SetZoom(After(VideoOptions.ZoomChoices.ToList(), _video.CurrentZoom));
                _vm.Status = "Zoom: " + _video.ZoomText; break;
            case "ToggleDeinterlace":
                _video.SetDeinterlace(_video.CurrentDeinterlace.Length == 0 ? "blend" : "");
                _vm.Status = "Deinterlace: " + _video.DeinterlaceText; break;
            case "Quit": Close(); break;
            case "LoopSetA": _vm.SetLoopA(); break;
            case "LoopSetB": _vm.SetLoopB(); break;
            case "LoopClear": _vm.ClearLoop(); break;
            case "MiniPlayer": ToggleMiniPlayer(); break;
            default: return false;
        }
        return true;
    }

    private static T After<T>(IReadOnlyList<T> list, T current)
    {
        int i = 0;
        while (i < list.Count && !Equals(list[i], current)) i++;
        return list[(i + 1) % list.Count];                 // a custom value starts again at the first choice
    }

    private void NextAudioDevice()
    {
        _av.RefreshDevices();
        var devices = _av.Devices.Where(d => d.Id.Length > 0).ToList();
        if (devices.Count == 0) { _vm.Status = "No audio devices found"; return; }
        var next = devices[(devices.FindIndex(d => d.IsActive) + 1) % devices.Count];
        _av.SelectDevice(next.Id);
        _vm.Status = "Audio device: " + next.Name;
    }

    private void PreviousSubtitle()
    {
        _av.RefreshTracks();
        var tracks = _av.SubtitleTracks.ToList();
        if (!tracks.Any(t => t.Id >= 0)) { _vm.Status = "No subtitle tracks"; return; }
        int i = tracks.FindIndex(t => t.IsActive);
        var previous = tracks[i <= 0 ? tracks.Count - 1 : i - 1];
        _av.SelectSubtitle(previous.Id);
        _vm.Status = "Subtitles: " + previous.Label;
    }

    // ---------------------------------------------------------------- Phase 2D: audio and subtitle menus, tools
    private static MenuItem Entry(string header, bool isChecked, RoutedEventHandler? click, bool enabled = true)
    {
        var mi = new MenuItem { Header = header.Replace("_", "__"), IsChecked = isChecked, IsEnabled = enabled };
        if (click != null) mi.Click += click;
        return mi;
    }
    private void AudioTracksOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, AudioTrackMenu)) return;
        _av.RefreshTracks();
        var m = AudioTrackMenu; m.Items.Clear();
        if (!_av.AudioTracks.Any(t => t.Id >= 0)) { m.Items.Add(Entry("(no audio tracks in this media)", false, null, false)); return; }
        m.Items.Add(Entry(_av.AudioSummary, false, null, false));
        m.Items.Add(new Separator());
        m.Items.Add(Entry("Default track (first)", false, (_, _) => _av.SelectDefaultAudio()));
        foreach (var t in _av.AudioTracks) { var id = t.Id; m.Items.Add(Entry(t.Label, t.IsActive, (_, _) => _av.SelectAudio(id))); }
    }
    private void SubTracksOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SubTrackMenu)) return;
        _av.RefreshTracks();
        var m = SubTrackMenu; m.Items.Clear();
        if (!_av.SubtitleTracks.Any(t => t.Id >= 0)) { m.Items.Add(Entry("(no subtitle tracks - use Add Subtitle File)", false, null, false)); return; }
        m.Items.Add(Entry(_av.SubtitleSummary, false, null, false));
        m.Items.Add(new Separator());
        foreach (var t in _av.SubtitleTracks) { var id = t.Id; m.Items.Add(Entry(t.Label, t.IsActive, (_, _) => _av.SelectSubtitle(id))); }
    }
    private void DevicesOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, AudioDeviceMenu)) return;
        _av.RefreshDevices();
        var m = AudioDeviceMenu; m.Items.Clear();
        var named = _av.Devices.Where(d => d.Id.Length > 0).ToList();
        if (named.Count == 0) { m.Items.Add(Entry("(device list unavailable)", false, null, false)); return; }
        m.Items.Add(Entry("Automatic (system default)", _av.PreferredDevice == null, (_, _) => _av.SelectDevice(null)));
        m.Items.Add(new Separator());
        foreach (var d in named) { var id = d.Id; m.Items.Add(Entry(d.Name, d.IsActive && _av.PreferredDevice != null, (_, _) => _av.SelectDevice(id))); }
    }
    private void NextAudio(object s, RoutedEventArgs e) => _av.CycleAudio();
    private void NextSubtitle(object s, RoutedEventArgs e) => _av.CycleSubtitle();
    private void AudioDelayUp(object s, RoutedEventArgs e) => _av.AdjustAudioDelay(50);
    private void AudioDelayDown(object s, RoutedEventArgs e) => _av.AdjustAudioDelay(-50);
    private void SubDelayUp(object s, RoutedEventArgs e) => _av.AdjustSubtitleDelay(50);
    private void SubDelayDown(object s, RoutedEventArgs e) => _av.AdjustSubtitleDelay(-50);
    private void ResetSync(object s, RoutedEventArgs e) => _av.ResetSync();
    // ---------------------------------------------------------------- Phase 3B: timeline, chapters, bookmarks, jump to time
    private void WireTimeline()
    {
        Timeline.Bookmarks = _bookmarks.Markers;
        Timeline.Chapters = _chapters.Chapters;
        _bookmarks.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BookmarkManager.Markers)) Timeline.Bookmarks = _bookmarks.Markers; };
        _chapters.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChapterManager.Chapters)) Timeline.Chapters = _chapters.Chapters;
            if (e.PropertyName is nameof(ChapterManager.CurrentText) or nameof(ChapterManager.Chapters))
            {
                ChapterLabel.Text = _chapters.CurrentText;
                ChapterLabel.Visibility = _chapters.CurrentText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        };
        Timeline.SetBinding(TimelineBar.CanSeekProperty, new System.Windows.Data.Binding(nameof(MainViewModel.CanSeek)) { Source = _vm, Mode = System.Windows.Data.BindingMode.OneWay });
        Timeline.SeekRequested += f => _vm.SeekFraction(f);               // one native seek, when the click or drag ends
        Timeline.MarkerClicked += m => _bookmarks.JumpToMarker(m);
        _player.MediaStarted += () => Dispatcher.BeginInvoke(new Action(_chapters.OnMediaStarted));   // LibVLC thread: hop to the UI thread
    }

    private void SetLoopA(object s, RoutedEventArgs e) => _vm.SetLoopA();
    private void SetLoopB(object s, RoutedEventArgs e) => _vm.SetLoopB();
    private void ClearLoop(object s, RoutedEventArgs e) => _vm.ClearLoop();
    private void CycleLoop(object s, RoutedEventArgs e) => _vm.CycleLoop();

    private void OpenJumpToTime()
    {
        if (_vm.DurationMs <= 0 || !_vm.HasLoadedMedia) { _vm.Status = "Play a video first to jump to a time"; return; }
        var w = new JumpToTimeWindow(_vm.DurationMs, _vm.CurrentTimeMs) { Owner = this };
        if (w.ShowDialog() == true) { if (_vm.SeekToMs(w.ResultMs)) _vm.Status = "Jumped to " + TimeFormat.Format(w.ResultMs); }
        Overlay.Focus();
    }
    private void JumpToTime(object s, RoutedEventArgs e) => OpenJumpToTime();

    private void OpenBookmarks()
    {
        _vm.ShowPlaylist = true;
        Tabs.SelectedItem = BookmarksTab;
    }
    private void ShowBookmarks(object s, RoutedEventArgs e) => OpenBookmarks();
    private void AddBookmark(object s, RoutedEventArgs e) => _bookmarks.Add(null, null);
    private void AddBookmarkFromPanel(object s, RoutedEventArgs e) => _bookmarks.AddFromPanel();
    private void PrevBookmark(object s, RoutedEventArgs e) => _bookmarks.Previous();
    private void NextBookmark(object s, RoutedEventArgs e) => _bookmarks.Next();
    private void PrevChapter(object s, RoutedEventArgs e) => _chapters.Previous();
    private void NextChapter(object s, RoutedEventArgs e) => _chapters.Next();

    private static BookmarkItem? ItemOf(object s) => (s as FrameworkElement)?.DataContext as BookmarkItem;
    private void BookmarkGo(object s, RoutedEventArgs e) { if (ItemOf(s) is { } b) _bookmarks.Jump(b); }
    private void BookmarkDelete(object s, RoutedEventArgs e) { if (ItemOf(s) is { } b) _bookmarks.Remove(b); }
    private void BookmarkEdit(object s, RoutedEventArgs e)
    {
        if (ItemOf(s) is not { } b) return;
        var w = new BookmarkEditWindow(b.Name, b.Note, b.TimeText) { Owner = this };
        if (w.ShowDialog() == true) _bookmarks.Update(b, w.BookmarkName, w.BookmarkNote);
    }
    private void BookmarkDouble(object s, MouseButtonEventArgs e)
    {
        // Only a double-click on the row itself jumps; the small buttons handle their own clicks.
        for (var d = e.OriginalSource as DependencyObject; d != null && !ReferenceEquals(d, BookmarkList); d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ButtonBase) return;
        if (BookmarkList.SelectedItem is BookmarkItem b) _bookmarks.Jump(b);
    }
    private void ClearBookmarks(object s, RoutedEventArgs e)
    {
        int n = _bookmarks.Items.Count;
        if (n == 0) return;
        if (MessageBox.Show(this, $"Delete all {n} bookmark{(n == 1 ? "" : "s")} for this media?\nThe media file itself is not changed. Bookmarks of other files are kept.", "Clear bookmarks", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _bookmarks.Clear();
    }

    private void ChaptersOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ChapterMenu)) return;
        ChapterMenu.Items.Clear();
        var list = _chapters.Chapters;
        if (list.Count < 2)
        {
            ChapterMenu.Items.Add(Entry(_chapters.IsSupported ? "(this media has no chapters)" : "(chapters are not available in this player build)", false, null, false));
            return;
        }
        for (int i = 0; i < list.Count && i < 200; i++)
        {
            int idx = i;
            ChapterMenu.Items.Add(Entry($"{i + 1}. {list[i].Name}   {TimeFormat.Format(list[i].StartMs)}", i == _chapters.CurrentIndex, (_, _) => _chapters.GoTo(idx)));
        }
    }

    private void ShowEqualizer(object s, RoutedEventArgs e)
    {
        if (_eqWin != null) { _eqWin.Activate(); return; }
        _eqWin = new EqualizerWindow(_av) { Owner = this };
        _eqWin.Closed += (_, _) => _eqWin = null;
        _eqWin.Show();
    }
    private void ShowAudioMixer(object s, RoutedEventArgs e)
    {
        if (_mixWin != null) { _mixWin.Activate(); return; }
        _mixWin = new AudioMixerWindow(_av) { Owner = this };
        _mixWin.Closed += (_, _) => _mixWin = null;
        _mixWin.Show();
    }
    private void ShowSync(object s, RoutedEventArgs e)
    {
        if (_syncWin != null) { _syncWin.Activate(); return; }
        _syncWin = new SyncWindow(_av) { Owner = this };
        _syncWin.Closed += (_, _) => _syncWin = null;
        _syncWin.Show();
    }
    private void ShowSubSettings(object s, RoutedEventArgs e)
    {
        if (_subWin != null) { _subWin.Activate(); return; }
        _subWin = new SubtitleSettingsWindow(_av) { Owner = this };
        _subWin.Closed += (_, _) => _subWin = null;
        _subWin.Show();
    }

    // ---------------------------------------------------------------- Phase 3D: media information
    private void ShowMediaInformation(object s, RoutedEventArgs e) => OpenMediaInformation();

    /// <summary>
    /// Opens (or reuses) the one Media Information window. With no path it inspects the file that is playing, else the selected playlist item.
    /// Inspecting never plays, pauses, seeks or changes anything: it parses a separate, disposable Media object.
    /// </summary>
    private void OpenMediaInformation(string? path = null)
    {
        path ??= _vm.PlayingPath ?? _vm.PlayingStreamUrl ?? _vm.Selected?.Path;
        if (MediaSource.IsNetwork(path))
        {
            MessageBox.Show(DialogOwner, "Media Information is available for local files only.", "Media Information", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            MessageBox.Show(DialogOwner, "Open or select a file first, then choose Media Information.", "Media Information", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_infoWin == null)
        {
            _inspect ??= new MediaInspectionService(_player.CreateMediaInspector());
            _infoWin = new MediaInformationWindow(new MediaInformationViewModel(_inspect, BuildLiveContext), Fades) { Owner = this };
            _infoWin.Closed += (_, _) => _infoWin = null;
            _infoWin.Show();
        }
        else if (_infoWin.WindowState == WindowState.Minimized) _infoWin.WindowState = WindowState.Normal;
        _infoWin.Activate();
        _infoWin.Inspect(path);
    }

    /// <summary>Playback-only facts (selected tracks, added subtitle files, chapters, a state snapshot). Null unless this exact file is the one loaded.</summary>
    private LiveContext? BuildLiveContext(string path)
    {
        if (_vm.PlayingPath is not { } playing || !string.Equals(playing, ResumeRules.NormalizePath(path), StringComparison.OrdinalIgnoreCase)) return null;
        if (!_vm.HasLoadedMedia) return null;
        int audio = _player.AudioTrack, sub = _player.SubtitleTrack;
        string? Name(IReadOnlyList<TrackInfo> l, int id) => l.FirstOrDefault(t => t.Id == id)?.Name;
        string? device = null;
        try { var id = _player.CurrentAudioDevice; if (id != null) device = _player.AudioDevices.FirstOrDefault(d => d.Id == id)?.Name; } catch { }
        string state; try { state = _player.Native.State.ToString(); } catch { state = _player.IsPlaying ? "Playing" : "Unknown"; }
        var diag = new PlaybackDiagnostics(state, _player.Time, _player.Length, _player.IsSeekable,
            audio >= 0 ? Name(_player.AudioTracks, audio) : null, sub >= 0 ? Name(_player.SubtitleTracks, sub) : null,
            _vm.Speed, device, AppInfo.EngineVersion, DateTime.Now);
        return new LiveContext(audio >= 0 ? audio : null, sub >= 0 ? sub : null, _av.ExternalSubtitles.ToList(), _chapters.Chapters.ToList(), diag);
    }

    // ---------------------------------------------------------------- Phase 3A: video effects
    private void ShowVideoEffects(object s, RoutedEventArgs e) => OpenVideoEffects();
    private void OpenVideoEffects()
    {
        if (_fxWin != null)
        {
            if (_fxWin.WindowState == WindowState.Minimized) _fxWin.WindowState = WindowState.Normal;
            _fxWin.Activate();
            return;
        }
        _fxWin = new VideoEffectsWindow(_video, Fades) { Owner = this };
        _fxWin.Closed += (_, _) => _fxWin = null;
        _fxWin.Show();
    }
    private void ResetVideoSettings(object s, RoutedEventArgs e) => _video.ResetEverythingCommand.Execute(null);

    private void AspectOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, AspectMenu)) return;
        var m = AspectMenu; m.Items.Clear();
        string cur = _video.CurrentAspect;
        foreach (var c in VideoOptions.AspectChoices) { var v = c.Value; m.Items.Add(Entry(c.Label, cur == v, (_, _) => _video.SetAspect(v))); }
        if (cur.Length > 0 && !VideoOptions.AspectChoices.Any(c => c.Value == cur)) m.Items.Add(Entry("Custom: " + cur, true, null, false));
        m.Items.Add(new Separator());
        m.Items.Add(Entry("Custom ratio...", false, (_, _) => OpenVideoEffects()));
    }
    private void ZoomOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ZoomMenu)) return;
        var m = ZoomMenu; m.Items.Clear();
        float cur = _video.CurrentZoom;
        foreach (var z in VideoOptions.ZoomChoices)
        {
            var zz = z;
            string label = z <= 0 ? "Fit to window (default)" : z == 1f ? "1.0x (original size)" : VideoOptions.ZoomLabel(z);
            m.Items.Add(Entry(label, Math.Abs(cur - z) < 0.001f, (_, _) => _video.SetZoom(zz)));
        }
        if (cur > 0 && !VideoOptions.ZoomChoices.Any(z => Math.Abs(z - cur) < 0.001f)) m.Items.Add(Entry("Custom: " + VideoOptions.ZoomLabel(cur), true, null, false));
        m.Items.Add(new Separator());
        m.Items.Add(Entry("Custom zoom...", false, (_, _) => OpenVideoEffects()));
        m.Items.Add(Entry("Reset zoom", false, (_, _) => _video.SetZoom(0)));
    }
    private void CropOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, CropMenu)) return;
        var m = CropMenu; m.Items.Clear();
        string cur = _video.CurrentCrop;
        foreach (var c in VideoOptions.CropChoices) { var v = c.Value; m.Items.Add(Entry(c.Label, cur == v, (_, _) => _video.SetCrop(v))); }
        if (cur.Length > 0 && !VideoOptions.CropChoices.Any(c => c.Value == cur)) m.Items.Add(Entry(_video.CropText, true, null, false));
        m.Items.Add(new Separator());
        m.Items.Add(Entry("Custom crop...", false, (_, _) => OpenVideoEffects()));
    }
    private void DeinterlaceOpened(object s, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, DeinterlaceMenu)) return;
        var m = DeinterlaceMenu; m.Items.Clear();
        string cur = _video.CurrentDeinterlace;
        m.Items.Add(Entry("For interlaced video only", false, null, false));
        m.Items.Add(new Separator());
        foreach (var c in VideoOptions.DeinterlaceChoices) { var v = c.Value; m.Items.Add(Entry(c.Label, cur == v, (_, _) => _video.SetDeinterlace(v))); }
    }

    // ---------------------------------------------------------------- Phase 2E: Preferences
    private void ShowPreferences(object s, RoutedEventArgs e) => OpenPreferences();
    private void OpenPreferences()
    {
        if (_prefWin != null)
        {
            if (_prefWin.WindowState == WindowState.Minimized) _prefWin.WindowState = WindowState.Normal;
            _prefWin.Activate();
            return;
        }
        var actions = new PreferencesActions
        {
            RecentCount = () => _lib.Recent.Count,
            LibraryFolderCount = () => _lib.Folders.Count,
            ClearRecentHistory = () => { _lib.ClearRecent(); _vm.Status = "Recent history cleared"; },
            RemoveAllLibraryFolders = async () => { await _lib.RemoveAllFoldersAsync(); _vm.Status = "Library folders removed (your files were not touched)"; },
            ClearResumePositions = _vm.ClearResumePoints,
            SavePlaylistsNow = () => { _mgr.SaveNow(); _vm.Status = "Playlists saved"; },
        };
        _prefWin = new PreferencesWindow(_settings, actions) { Owner = this };
        _prefWin.Closed += (_, _) => _prefWin = null;
        _prefWin.Show();
        RaiseDialogs();
    }

    private void Quit(object s, RoutedEventArgs e) => Close();
    private void About(object s, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();
}
