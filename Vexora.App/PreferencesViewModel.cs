using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vexora.Core;
namespace Vexora.App;

public sealed class AccentSwatch
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Hex { get; init; } = "";
    public Brush Brush { get; init; } = Brushes.Transparent;
    public bool IsSelected { get; init; }
    public string Tip => $"{Name} ({Hex})";
}

/// <summary>
/// Everything the Preferences window shows. Each property reads and writes the one shared <see cref="AppSettings"/> through
/// <see cref="SettingsService"/>, so a change is applied to the running application immediately and saved automatically.
/// </summary>
public partial class PreferencesViewModel : ObservableObject, IDisposable
{
    private const string DefaultMessage = "Changes are applied immediately and saved automatically.";
    private readonly SettingsService _settings;
    private readonly PreferencesActions _actions;
    private readonly DispatcherTimer _messageTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _busy;
    private string _hexText = "";

    public PreferencesViewModel(SettingsService settings, PreferencesActions actions)
    {
        _settings = settings;
        _actions = actions;
        _messageTimer.Tick += (_, _) => { _messageTimer.Stop(); Message = DefaultMessage; };
        message = DefaultMessage;
        foreach (var a in ShortcutActions.All) Shortcuts.Add(new ShortcutRow(a, settings.Current.Shortcuts.Get(a.Id)));
        _hexText = A.AccentColor;
        RefreshSwatches();
        settings.Changed += OnExternalChange;
        // Finding the LibVLC version means looking through the install folder, so do it off the UI thread.
        _ = Task.Run(() => AppInfo.EngineVersion).ContinueWith(t => { if (t.IsCompletedSuccessfully) EngineVersion = t.Result; }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    public void Dispose()
    {
        _settings.Changed -= OnExternalChange;
        _messageTimer.Stop();
    }

    private GeneralSettings G => _settings.Current.General;
    private AppearanceSettings A => _settings.Current.Appearance;
    private PlaybackSettings P => _settings.Current.Playback;
    private LibrarySettings L => _settings.Current.Library;
    private PlaylistSettings Pl => _settings.Current.Playlist;

    // ---- plumbing ----
    private void Commit(string section)
    {
        _busy = true;
        try { _settings.Notify(section); }
        finally { _busy = false; }
    }

    /// <summary>Writes one value, saves, applies it everywhere, and re-reads it (the settings may have corrected it).</summary>
    private void Put<T>(T current, T value, Action<T> apply, string section, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        apply(value);
        Commit(section);
        OnPropertyChanged(name);
    }

    private void OnExternalChange(string section)
    {
        if (_busy) return;                      // our own change: the property that caused it already updated itself
        _hexText = A.AccentColor;
        OnPropertyChanged(string.Empty);        // imports and resets change many values at once: re-read everything
        RefreshShortcuts();
        RefreshSwatches();
    }

    [ObservableProperty] private string message = "";
    public void Flash(string text) { Message = text; _messageTimer.Stop(); _messageTimer.Start(); }

    // ---- General ----
    public bool StartWithWindows { get => G.StartWithWindows; set => Put(G.StartWithWindows, value, v => G.StartWithWindows = v, "General"); }
    public bool RememberWindowBounds { get => G.RememberWindowBounds; set => Put(G.RememberWindowBounds, value, v => G.RememberWindowBounds = v, "General"); }
    public bool StartMaximized { get => G.StartMaximized; set => Put(G.StartMaximized, value, v => G.StartMaximized = v, "General"); }
    public bool RestoreLastSection { get => G.RestoreLastSection; set => Put(G.RestoreLastSection, value, v => G.RestoreLastSection = v, "General"); }
    public bool RememberLastMedia { get => G.RememberLastMedia; set => Put(G.RememberLastMedia, value, v => G.RememberLastMedia = v, "General"); }
    public int StartupBehavior { get => G.StartupBehavior; set => Put(G.StartupBehavior, value, v => G.StartupBehavior = v, "General"); }

    // ---- Appearance ----
    public int Theme { get => A.Theme; set => Put(A.Theme, value, v => A.Theme = v, "Appearance"); }
    public int Density { get => A.Density; set => Put(A.Density, value, v => A.Density = v, "Appearance"); }
    public bool SmoothTransitions { get => A.SmoothTransitions; set => Put(A.SmoothTransitions, value, v => A.SmoothTransitions = v, "Appearance"); }
    public int ScaleIndex
    {
        get => Math.Max(0, Array.IndexOf(AppearanceSettings.ScaleChoices, A.UiScale));
        set { if (value >= 0 && value < AppearanceSettings.ScaleChoices.Length) Put(A.UiScale, AppearanceSettings.ScaleChoices[value], v => A.UiScale = v, "Appearance"); OnPropertyChanged(); }
    }

    public ObservableCollection<AccentSwatch> Swatches { get; } = new();

    private void RefreshSwatches()
    {
        Swatches.Clear();
        for (int i = 0; i <= AppearanceSettings.AccentCustom; i++)
        {
            string hex = i < AppearanceSettings.AccentHex.Length ? AppearanceSettings.AccentHex[i] : A.CustomAccent;
            Swatches.Add(new AccentSwatch
            {
                Index = i, Hex = hex, IsSelected = A.Accent == i,
                Name = i < AppearanceSettings.AccentNames.Length ? AppearanceSettings.AccentNames[i] : "Custom",
                Brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))
            });
        }
        OnPropertyChanged(nameof(HexPreview));
    }

    [RelayCommand]
    private void PickAccent(int index)
    {
        if (index < 0 || index > AppearanceSettings.AccentCustom) return;
        A.Accent = index;
        Commit("Appearance");
        _hexText = A.AccentColor; HexError = "";
        OnPropertyChanged(nameof(HexText));
        RefreshSwatches();
    }

    /// <summary>Text box for a custom colour. A valid value is applied while typing; an invalid one is only flagged.</summary>
    public string HexText
    {
        get => _hexText;
        set
        {
            _hexText = value ?? "";
            if (AppearanceSettings.TryNormalizeHex(_hexText, out var hex))
            {
                HexError = "";
                A.CustomAccent = hex; A.Accent = AppearanceSettings.AccentCustom;
                Commit("Appearance");
                RefreshSwatches();
            }
            else HexError = _hexText.Trim().Length == 0 ? "" : "Use a colour such as #7C5CFF (3 or 6 hex digits).";
            OnPropertyChanged();
            OnPropertyChanged(nameof(HexPreview));
        }
    }

    [ObservableProperty] private string hexError = "";

    public Brush HexPreview =>
        AppearanceSettings.TryNormalizeHex(_hexText, out var h) ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)) : Brushes.Transparent;

    // ---- Playback ----
    public int DefaultVolume { get => P.DefaultVolume; set { Put(P.DefaultVolume, value, v => P.DefaultVolume = v, "Playback"); } }
    public int SpeedIndex
    {
        get => Math.Max(0, Array.IndexOf(PlaybackSettings.SpeedChoices, P.DefaultSpeed));
        set { if (value >= 0 && value < PlaybackSettings.SpeedChoices.Length) Put(P.DefaultSpeed, PlaybackSettings.SpeedChoices[value], v => P.DefaultSpeed = v, "Playback"); OnPropertyChanged(); }
    }
    public bool AutoplayNext { get => P.AutoplayNext; set => Put(P.AutoplayNext, value, v => P.AutoplayNext = v, "Playback"); }
    public bool ClickToPause { get => P.ClickToPause; set => Put(P.ClickToPause, value, v => P.ClickToPause = v, "Playback"); }
    private EngineSettings E => P.Engine;
    public bool EngShowControlsInFullscreen { get => E.ShowControlsInFullscreen; set => Put(E.ShowControlsInFullscreen, value, v => E.ShowControlsInFullscreen = v, "Playback"); }
    public bool EngPauseWhenMinimized { get => E.PauseWhenMinimized; set => Put(E.PauseWhenMinimized, value, v => E.PauseWhenMinimized = v, "Playback"); }
    public bool EngStartVideoFullscreen { get => E.StartVideoFullscreen; set => Put(E.StartVideoFullscreen, value, v => E.StartVideoFullscreen = v, "Playback"); }
    public bool EngSaveRecentItems { get => E.SaveRecentItems; set => Put(E.SaveRecentItems, value, v => E.SaveRecentItems = v, "Playback"); }
    public bool EngEnableAudio { get => E.EnableAudio; set => Put(E.EnableAudio, value, v => E.EnableAudio = v, "Playback"); }
    public bool EngAlwaysDefaultVolume { get => E.AlwaysDefaultVolume; set => Put(E.AlwaysDefaultVolume, value, v => E.AlwaysDefaultVolume = v, "Playback"); }
    public bool EngTimeStretch { get => E.TimeStretch; set => Put(E.TimeStretch, value, v => E.TimeStretch = v, "Playback"); }
    public bool EngNormalizeVolume { get => E.NormalizeVolume; set => Put(E.NormalizeVolume, value, v => E.NormalizeVolume = v, "Playback"); }
    public double EngNormalizeLevel { get => E.NormalizeLevel; set => Put(E.NormalizeLevel, value, v => E.NormalizeLevel = v, "Playback"); }
    public int EngReplayGain { get => E.ReplayGain; set => Put(E.ReplayGain, value, v => E.ReplayGain = v, "Playback"); }
    public string EngAudioLanguage { get => E.AudioLanguage; set { Put(E.AudioLanguage, EngineSettings.CleanLanguage(value), v => E.AudioLanguage = v, "Playback"); OnPropertyChanged(); } }
    public bool EngEnableVideo { get => E.EnableVideo; set => Put(E.EnableVideo, value, v => E.EnableVideo = v, "Playback"); }
    public bool EngEnableSubtitles { get => E.EnableSubtitles; set => Put(E.EnableSubtitles, value, v => E.EnableSubtitles = v, "Playback"); }
    public string EngSubtitleLanguage { get => E.SubtitleLanguage; set { Put(E.SubtitleLanguage, EngineSettings.CleanLanguage(value), v => E.SubtitleLanguage = v, "Playback"); OnPropertyChanged(); } }
    public int EngSubtitleEncoding { get => E.SubtitleEncoding; set => Put(E.SubtitleEncoding, value, v => E.SubtitleEncoding = v, "Playback"); }
    public string EngSubtitleFont { get => E.SubtitleFont; set { Put(E.SubtitleFont, EngineSettings.CleanFont(value), v => E.SubtitleFont = v, "Playback"); OnPropertyChanged(); } }
    public int EngHardwareDecoding { get => E.HardwareDecoding; set => Put(E.HardwareDecoding, value, v => E.HardwareDecoding = v, "Playback"); }
    public bool EngFastSeek { get => E.FastSeek; set => Put(E.FastSeek, value, v => E.FastSeek = v, "Playback"); }
    public int EngSkipLoopFilter { get => E.SkipLoopFilter; set => Put(E.SkipLoopFilter, value, v => E.SkipLoopFilter = v, "Playback"); }
    public bool EngPreloadMkv { get => E.PreloadMkv; set => Put(E.PreloadMkv, value, v => E.PreloadMkv = v, "Playback"); }
    public int EngNetworkCache { get => Math.Max(0, Array.IndexOf(EngineSettings.CacheChoices, E.NetworkCacheMs)); set { if (value >= 0 && value < EngineSettings.CacheChoices.Length) Put(E.NetworkCacheMs, EngineSettings.CacheChoices[value], v => E.NetworkCacheMs = v, "Playback"); } }
    public string EngHttpProxy { get => E.HttpProxy; set { Put(E.HttpProxy, EngineSettings.CleanProxy(value), v => E.HttpProxy = v, "Playback"); OnPropertyChanged(); } }
    public bool EngRtspTcp { get => E.RtspTcp; set => Put(E.RtspTcp, value, v => E.RtspTcp = v, "Playback"); }
    public int WheelVertical { get => P.WheelVertical; set => Put(P.WheelVertical, value, v => P.WheelVertical = v, "Playback"); }
    public int WheelHorizontal { get => P.WheelHorizontal; set => Put(P.WheelHorizontal, value, v => P.WheelHorizontal = v, "Playback"); }
    public int LowEndMode { get => P.LowEndMode; set => Put(P.LowEndMode, value, v => P.LowEndMode = v, "Playback"); }
    public bool SeekPreview { get => P.SeekPreview; set => Put(P.SeekPreview, value, v => P.SeekPreview = v, "Playback"); }
    public int ControlsHideSeconds { get => P.ControlsHideSeconds; set => Put(P.ControlsHideSeconds, value, v => P.ControlsHideSeconds = v, "Playback"); }
    public bool AutoPlayOnOpen { get => P.AutoPlayOnOpen; set => Put(P.AutoPlayOnOpen, value, v => P.AutoPlayOnOpen = v, "Playback"); }
    public int ResumeMode { get => P.ResumeMode; set { Put(P.ResumeMode, value, v => P.ResumeMode = v, "Playback"); OnPropertyChanged(nameof(ResumeModeHelp)); } }
    public string ResumeModeHelp => P.ResumeMode switch
    {
        PlaybackSettings.ResumeAsk => "Ask: a dialog offers Resume, Start over or Cancel when you open a file you stopped part-way through.",
        PlaybackSettings.ResumeAlways => "Always: opening such a file continues from where you stopped, with no question. A file that has changed since then is still asked about.",
        _ => "Never: files always start from the beginning. Positions are still remembered for the Continue Watching tab.",
    };
    public int CompletionPercent { get => P.CompletionPercent; set => Put(P.CompletionPercent, value, v => P.CompletionPercent = v, "Playback"); }
    public bool KeepResumeOnStop { get => P.KeepResumeOnStop; set => Put(P.KeepResumeOnStop, value, v => P.KeepResumeOnStop = v, "Playback"); }
    public int SeekForward { get => P.SeekForwardSeconds; set => Put(P.SeekForwardSeconds, value, v => P.SeekForwardSeconds = v, "Playback"); }
    public int SeekBackward { get => P.SeekBackwardSeconds; set => Put(P.SeekBackwardSeconds, value, v => P.SeekBackwardSeconds = v, "Playback"); }
    public int ShortSeekForward { get => P.ShortSeekForwardSeconds; set => Put(P.ShortSeekForwardSeconds, value, v => P.ShortSeekForwardSeconds = v, "Playback"); }
    public int ShortSeekBackward { get => P.ShortSeekBackwardSeconds; set => Put(P.ShortSeekBackwardSeconds, value, v => P.ShortSeekBackwardSeconds = v, "Playback"); }

    // ---- Library ----
    public bool IncludeSubfolders { get => L.IncludeSubfolders; set => Put(L.IncludeSubfolders, value, v => L.IncludeSubfolders = v, "Library"); }
    public bool AutoRescanAtStartup { get => L.AutoRescanAtStartup; set => Put(L.AutoRescanAtStartup, value, v => L.AutoRescanAtStartup = v, "Library"); }
    public bool MonitorFolderChanges { get => L.MonitorFolderChanges; set => Put(L.MonitorFolderChanges, value, v => L.MonitorFolderChanges = v, "Library"); }
    public bool IncludeHiddenFiles { get => L.IncludeHiddenFiles; set => Put(L.IncludeHiddenFiles, value, v => L.IncludeHiddenFiles = v, "Library"); }
    public bool IncludeExtendedFormats { get => L.IncludeExtendedFormats; set => Put(L.IncludeExtendedFormats, value, v => L.IncludeExtendedFormats = v, "Library"); }
    public int DefaultFilter { get => L.DefaultFilter; set => Put(L.DefaultFilter, value, v => L.DefaultFilter = v, "Library"); }
    public int DefaultSort { get => L.DefaultSort; set => Put(L.DefaultSort, value, v => L.DefaultSort = v, "Library"); }
    public int MissingFileBehavior { get => L.MissingFileBehavior; set => Put(L.MissingFileBehavior, value, v => L.MissingFileBehavior = v, "Library"); }

    // ---- Playlist ----
    public int OpenPanelBehavior { get => Pl.OpenPanelBehavior; set => Put(Pl.OpenPanelBehavior, value, v => Pl.OpenPanelBehavior = v, "Playlist"); }
    public bool ConfirmClear { get => Pl.ConfirmClear; set => Put(Pl.ConfirmClear, value, v => Pl.ConfirmClear = v, "Playlist"); }
    public bool ConfirmRemoveMultiple { get => Pl.ConfirmRemoveMultiple; set => Put(Pl.ConfirmRemoveMultiple, value, v => Pl.ConfirmRemoveMultiple = v, "Playlist"); }
    public bool AutoSavePlaylists
    {
        get => Pl.AutoSave;
        set { Put(Pl.AutoSave, value, v => Pl.AutoSave = v, "Playlist"); OnPropertyChanged(nameof(ManualSaveVisible)); }
    }
    public bool ManualSaveVisible => !Pl.AutoSave;
    public bool RestoreLastPlaylist { get => Pl.RestoreLastPlaylist; set => Put(Pl.RestoreLastPlaylist, value, v => Pl.RestoreLastPlaylist = v, "Playlist"); }
    public int ShuffleStartup { get => Pl.ShuffleStartup; set => Put(Pl.ShuffleStartup, value, v => Pl.ShuffleStartup = v, "Playlist"); }
    public int RepeatStartup { get => Pl.RepeatStartup; set => Put(Pl.RepeatStartup, value, v => Pl.RepeatStartup = v, "Playlist"); }

    [RelayCommand] private void SavePlaylistsNow() { _actions.SavePlaylistsNow(); Flash("Playlists saved."); }

    // ---- Keyboard shortcuts ----
    public ObservableCollection<ShortcutRow> Shortcuts { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasShortcutMessage))] private string shortcutMessage = "";
    public bool HasShortcutMessage => ShortcutMessage.Length > 0;
    [ObservableProperty] private bool shortcutMessageIsError;

    private void RefreshShortcuts()
    {
        foreach (var r in Shortcuts) r.Gesture = _settings.Current.Shortcuts.Get(r.ActionId);
    }

    public void ReportShortcutProblem(string text) { ShortcutMessage = text; ShortcutMessageIsError = true; }

    /// <summary>Assigns a key combination to an action. Refuses invalid keys and anything already used by another action.</summary>
    public bool TryAssign(ShortcutRow row, string gesture)
    {
        if (!ShortcutGesture.TryNormalize(gesture, out var g, out var error)) { ReportShortcutProblem(error); return false; }
        var other = Shortcuts.FirstOrDefault(r => r != row && string.Equals(r.Gesture, g, StringComparison.OrdinalIgnoreCase));
        if (other != null)
        {
            ReportShortcutProblem($"{ShortcutGesture.Display(g)} is already used by \"{other.Label}\". Clear or change that shortcut first.");
            return false;
        }
        WriteShortcut(row.ActionId, g);
        ShortcutMessage = $"{row.Label}: {ShortcutGesture.Display(g)}"; ShortcutMessageIsError = false;
        return true;
    }

    private void WriteShortcut(string id, string gesture)
    {
        _settings.Current.Shortcuts.Bindings[id] = gesture;
        Commit("Shortcuts");
        RefreshShortcuts();
    }

    [RelayCommand] private void ClearShortcut(ShortcutRow row)
    {
        WriteShortcut(row.ActionId, "");
        ShortcutMessage = $"{row.Label}: shortcut removed"; ShortcutMessageIsError = false;
    }

    [RelayCommand] private void ResetShortcut(ShortcutRow row) => TryAssign(row, row.Default);

    // ---- Advanced ----
    public string DataFolder => _settings.DataDirectory;
    public string Version => AppInfo.Version;
    public string Runtime => AppInfo.Runtime;
    public string Platform => AppInfo.Platform;
    public string ExePath => AppInfo.ExePath;
    public string InstallFolder => AppInfo.InstallFolder;
    [ObservableProperty] private string engineVersion = "Detecting...";

    public string? ExportTo(string path)
    {
        try { File.WriteAllText(path, _settings.Export(), new UTF8Encoding(false)); return null; }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>Reads and validates a backup file without applying anything.</summary>
    public bool ReadBackup(string path, out AppSettings? parsed, out string message)
    {
        parsed = null;
        string json;
        try
        {
            if (new FileInfo(path).Length > 1_000_000) { message = "The file is too large to be a VEXORA preferences backup."; return false; }
            json = File.ReadAllText(path);
        }
        catch (Exception ex) { message = "The file could not be read: " + ex.Message; return false; }
        if (!_settings.ValidateImport(json, out parsed, out var error, out var adjusted)) { message = error; return false; }
        message = adjusted ? "Some values in the backup were out of range and will be corrected." : "";
        return true;
    }

    public void ApplyBackup(AppSettings parsed) => _settings.ApplyImport(parsed);

    public void ResetSection(string section) => _settings.ResetSection(section);
    public void ResetAll() => _settings.ResetPreferences();

    public int RecentCount => _actions.RecentCount();
    public int LibraryFolderCount => _actions.LibraryFolderCount();
    public void ClearRecentHistory() => _actions.ClearRecentHistory();
    public Task RemoveAllLibraryFolders() => _actions.RemoveAllLibraryFolders();
    public void ClearResumePositions() => _actions.ClearResumePositions();
}
