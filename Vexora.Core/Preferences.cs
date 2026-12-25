using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 2E preference sections. Plain data classes: every Sanitize() brings damaged or
// out-of-range values back to something safe, so a hand-edited or old file never breaks the app.
// Choices are stored as small integers so the JSON stays readable and migration-friendly.
// ---------------------------------------------------------------------------------------------

public sealed class GeneralSettings
{
    public const int StartEmpty = 0, StartRestore = 1;

    public bool StartWithWindows { get; set; }
    public bool RememberWindowBounds { get; set; } = true;
    public bool StartMaximized { get; set; }
    public bool RestoreLastSection { get; set; } = true;
    public bool RememberLastMedia { get; set; } = true;
    public int StartupBehavior { get; set; } = StartEmpty;   // 0 empty player, 1 restore previous session

    public GeneralSettings Sanitize()
    {
        StartupBehavior = StartupBehavior == StartRestore ? StartRestore : StartEmpty;
        return this;
    }
}

public sealed class AppearanceSettings
{
    public const int ThemeDark = 0, ThemeLight = 1, ThemeSystem = 2;
    public const int AccentCustom = 6;
    public static readonly string[] AccentNames = { "Violet", "Blue", "Teal", "Green", "Orange", "Red" };
    public static readonly string[] AccentHex = { "#7C5CFF", "#3B82F6", "#14B8A6", "#22C55E", "#F97316", "#EF4444" };
    public static readonly int[] ScaleChoices = { 90, 100, 110, 125, 150 };

    public int Theme { get; set; } = ThemeDark;
    public int Accent { get; set; }                         // 0-5 presets, 6 = custom colour
    public string CustomAccent { get; set; } = "#7C5CFF";
    public int Density { get; set; }                        // 0 standard, 1 compact
    public int UiScale { get; set; } = 100;                 // percent, one of ScaleChoices
    public bool SmoothTransitions { get; set; } = true;     // brief fade of the toolbar and side panel when theme or accent change

    /// <summary>The colour that is currently selected as #RRGGBB.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AccentColor => Accent >= 0 && Accent < AccentHex.Length ? AccentHex[Accent] : CustomAccent;

    /// <summary>Accepts #RGB, #RRGGBB (with or without #) and returns upper-case #RRGGBB.</summary>
    public static bool TryNormalizeHex(string? text, out string hex)
    {
        hex = "";
        var t = (text ?? "").Trim().TrimStart('#');
        if (t.Length == 3 && Regex.IsMatch(t, "^[0-9A-Fa-f]{3}$")) t = string.Concat(t.Select(c => $"{c}{c}"));
        if (t.Length != 6 || !Regex.IsMatch(t, "^[0-9A-Fa-f]{6}$")) return false;
        hex = "#" + t.ToUpperInvariant();
        return true;
    }

    public AppearanceSettings Sanitize()
    {
        Theme = Theme is >= 0 and <= 2 ? Theme : ThemeDark;
        Accent = Accent is >= 0 and <= AccentCustom ? Accent : 0;
        if (!TryNormalizeHex(CustomAccent, out var h)) h = AccentHex[0];
        CustomAccent = h;
        Density = Density == 1 ? 1 : 0;
        UiScale = ScaleChoices.OrderBy(c => Math.Abs(c - UiScale)).First();
        return this;
    }
}

public sealed class PlaybackSettings
{
    public const int ResumeNever = 0, ResumeAsk = 1, ResumeAlways = 2;
    public static readonly double[] SpeedChoices = { 0.5, 0.75, 1, 1.25, 1.5, 2 };

    public int DefaultVolume { get; set; } = 100;
    public double DefaultSpeed { get; set; } = 1;
    public bool AutoplayNext { get; set; } = true;
    /// <summary>Idle seconds before the full-screen control bar hides; 0 = never.</summary>
    public int ControlsHideSeconds { get; set; } = ControlBarRules.DefaultSeconds;
    /// <summary>Show a small picture above the timeline while pointing at it.</summary>
    public bool SeekPreview { get; set; } = true;
    /// <summary>0 automatic (weak hardware only), 1 on, 2 off. See <see cref="LowEnd"/>.</summary>
    public int LowEndMode { get; set; }
    /// <summary>Phase 7I. The floating mini player stays above other windows.</summary>
    public bool MiniPlayerTopmost { get; set; } = true;
    public int MiniPlayerHideSeconds { get; set; } = MiniPlayerRules.DefaultHideSeconds;
    /// <summary>A single click on the video plays or pauses it.</summary>
    public bool ClickToPause { get; set; } = true;
    /// <summary>The time label shows "-time left" instead of the total length.</summary>
    public bool ShowTimeLeft { get; set; }
    /// <summary>Phase 7D. Real-time visualizer for audio-only files.</summary>
    public bool VisualizerEnabled { get; set; } = true;
    public VisualizerStyle VisualizerStyle { get; set; }
    public bool VisualizerNeon { get; set; }
    public VisualizerPalette VisualizerPalette { get; set; }
    public bool AutoPlayOnOpen { get; set; } = true;
    public int ResumeMode { get; set; } = ResumeNever;
    /// <summary>Phase 3C. Percentage of the media after which it counts as watched and leaves Continue Watching (90-99).</summary>
    public int CompletionPercent { get; set; } = ResumeRules.DefaultCompletionPercent;
    /// <summary>Phase 3C. Off (default): Stop forgets the position, as before. On: Stop keeps it.</summary>
    public bool KeepResumeOnStop { get; set; }
    /// <summary>What each mouse wheel axis does over the video and the control bar (a <see cref="WheelAction"/> value).</summary>
    public int WheelVertical { get; set; } = (int)WheelAction.Volume;
    public int WheelHorizontal { get; set; } = (int)WheelAction.Position;
    public EngineSettings Engine { get; set; } = new();
    public int SeekForwardSeconds { get; set; } = 10;
    public int SeekBackwardSeconds { get; set; } = 10;
    /// <summary>The shorter jump (Shift+arrows).</summary>
    public int ShortSeekForwardSeconds { get; set; } = 5;
    public int ShortSeekBackwardSeconds { get; set; } = 5;

    public PlaybackSettings Sanitize()
    {
        if (!Enum.IsDefined((WheelAction)WheelVertical)) WheelVertical = (int)WheelAction.Volume;
        if (!Enum.IsDefined((WheelAction)WheelHorizontal)) WheelHorizontal = (int)WheelAction.Position;
        Engine = (Engine ?? new()).Sanitize();
        DefaultVolume = VolumeBoost.Clamp(DefaultVolume, extraLoud: false);
        ControlsHideSeconds = ControlBarRules.Clean(ControlsHideSeconds);
        MiniPlayerHideSeconds = MiniPlayerRules.CleanHideSeconds(MiniPlayerHideSeconds);
        if (double.IsNaN(DefaultSpeed) || double.IsInfinity(DefaultSpeed)) DefaultSpeed = 1;
        DefaultSpeed = SpeedChoices.OrderBy(s => Math.Abs(s - DefaultSpeed)).First();
        if (!Enum.IsDefined(VisualizerStyle)) VisualizerStyle = VisualizerStyle.Bars;
        if (!Enum.IsDefined(VisualizerPalette)) VisualizerPalette = VisualizerPalette.Theme;
        ResumeMode = ResumeMode is >= 0 and <= 2 ? ResumeMode : ResumeNever;
        LowEndMode = LowEndMode is >= LowEnd.Auto and <= LowEnd.Off ? LowEndMode : LowEnd.Auto;
        CompletionPercent = ResumeRules.ClampPercent(CompletionPercent);
        SeekForwardSeconds = Math.Clamp(SeekForwardSeconds, 1, 300);
        SeekBackwardSeconds = Math.Clamp(SeekBackwardSeconds, 1, 300);
        ShortSeekForwardSeconds = Math.Clamp(ShortSeekForwardSeconds, 1, 300);
        ShortSeekBackwardSeconds = Math.Clamp(ShortSeekBackwardSeconds, 1, 300);
        return this;
    }
}

public sealed class LibrarySettings
{
    public const int MissingAsk = 0, MissingStatus = 1, MissingRemove = 2;

    public bool IncludeSubfolders { get; set; } = true;
    public bool AutoRescanAtStartup { get; set; } = true;
    /// <summary>Phase 7J: watch the library folders while VEXORA is open. Old files without this value have it on.</summary>
    public bool MonitorFolderChanges { get; set; } = true;
    public bool IncludeHiddenFiles { get; set; }
    public bool IncludeExtendedFormats { get; set; }
    public int DefaultFilter { get; set; }            // 0 all, 1 video, 2 audio
    public int DefaultSort { get; set; }              // 0 A-Z, 1 Z-A
    public int MissingFileBehavior { get; set; } = MissingAsk;
    /// <summary>Phase 4A: 0 list view, 1 grid view. Old files without this value open in list view.</summary>
    public int ViewMode { get; set; }

    public LibrarySettings Sanitize()
    {
        DefaultFilter = DefaultFilter is >= 0 and <= 2 ? DefaultFilter : 0;
        DefaultSort = DefaultSort == 1 ? 1 : 0;
        MissingFileBehavior = MissingFileBehavior is >= 0 and <= 2 ? MissingFileBehavior : MissingAsk;
        ViewMode = ViewMode == 1 ? 1 : 0;
        return this;
    }
}

public sealed class ReminderSettings
{
    public bool Enabled { get; set; } = true;
    public bool InAppNotifications { get; set; } = true;
    public int DefaultLeadMinutes { get; set; } = 10;
    public int MissedGraceMinutes { get; set; } = 10;
    public int RetentionDays { get; set; } = 30;          // 0 = keep old reminders
    public int MaxActive { get; set; } = 200;

    public ReminderSettings Sanitize()
    {
        DefaultLeadMinutes = Math.Clamp(DefaultLeadMinutes, 0, ProgrammeBook.MaxLeadMinutes);
        MissedGraceMinutes = Math.Clamp(MissedGraceMinutes, 1, 120);
        RetentionDays = Math.Clamp(RetentionDays, 0, 365);
        MaxActive = Math.Clamp(MaxActive, 10, 1000);
        return this;
    }
}

public sealed class PlaylistSettings
{
    public int OpenPanelBehavior { get; set; }        // 0 leave as is, 1 show when several files are opened, 2 always show
    public bool ConfirmClear { get; set; } = true;
    public bool ConfirmRemoveMultiple { get; set; }
    public bool AutoSave { get; set; } = true;
    public bool RestoreLastPlaylist { get; set; } = true;
    public int ShuffleStartup { get; set; }           // 0 remember last state, 1 always off, 2 always on
    public int RepeatStartup { get; set; }            // 0 remember last state, 1 off, 2 repeat all, 3 repeat one

    public PlaylistSettings Sanitize()
    {
        OpenPanelBehavior = OpenPanelBehavior is >= 0 and <= 2 ? OpenPanelBehavior : 0;
        ShuffleStartup = ShuffleStartup is >= 0 and <= 2 ? ShuffleStartup : 0;
        RepeatStartup = RepeatStartup is >= 0 and <= 3 ? RepeatStartup : 0;
        return this;
    }
}

// ---------------------------------------------------------------------------------------------
// Keyboard shortcuts
// ---------------------------------------------------------------------------------------------

public sealed record ShortcutAction(string Id, string Label, string Group, string Default);

public static class ShortcutActions
{
    public static readonly IReadOnlyList<ShortcutAction> All = new ShortcutAction[]
    {
        new("PlayPause", "Play / Pause", "Playback", "Space"),
        new("Stop", "Stop", "Playback", "X"),
        new("Next", "Next track", "Playback", "N"),
        new("Previous", "Previous track", "Playback", "P"),
        new("SeekForward", "Seek forward", "Playback", "Right"),
        new("SeekBackward", "Seek backward", "Playback", "Left"),
        new("VolumeUp", "Volume up", "Audio", "Up"),
        new("VolumeDown", "Volume down", "Audio", "Down"),
        new("Mute", "Mute", "Audio", "M"),
        new("NextAudio", "Next audio track", "Audio", "B"),
        new("AudioDelayDown", "Audio delay -50 ms", "Audio", "J"),
        new("AudioDelayUp", "Audio delay +50 ms", "Audio", "K"),
        new("Fullscreen", "Full screen", "Video", "F"),
        new("VideoEffects", "Open Video Effects", "Video", "Ctrl+E"),
        new("ToggleSubtitles", "Subtitles on / off", "Subtitles", "S"),
        new("NextSubtitle", "Next subtitle track", "Subtitles", "V"),
        new("SubDelayDown", "Subtitle delay -50 ms", "Subtitles", "G"),
        new("SubDelayUp", "Subtitle delay +50 ms", "Subtitles", "H"),
        new("ResetSync", "Reset audio and subtitle delay", "Subtitles", "Ctrl+D0"),
        new("JumpToTime", "Jump to time", "Playback", "Ctrl+T"),
        new("PrevChapter", "Previous chapter", "Playback", "Ctrl+PageUp"),
        new("NextChapter", "Next chapter", "Playback", "Ctrl+PageDown"),
        new("AddBookmark", "Add bookmark", "Bookmarks", "Ctrl+B"),
        new("PrevBookmark", "Previous bookmark", "Bookmarks", "Ctrl+Left"),
        new("NextBookmark", "Next bookmark", "Bookmarks", "Ctrl+Right"),
        new("ShowBookmarks", "Show bookmarks", "Bookmarks", "Ctrl+Shift+B"),
        new("OpenFile", "Open file", "General", "Ctrl+O"),
        new("OpenPreferences", "Open Preferences", "General", "Ctrl+OemComma"),
        // Phase 3D. Added last on purpose: if an older settings.json already uses Ctrl+I for another action, that binding wins and this one
        // simply starts unassigned (ShortcutSettings.Sanitize never lets two actions share a key), so no saved shortcut is ever taken over.
        new("MediaInformation", "Media information", "General", "Ctrl+I"),
        // Phase 3E. Added last for the same reason. The manager shortcut arrives with the Screenshot Manager window; Alt combinations are not allowed by ShortcutGesture.
        new("CaptureScreenshot", "Capture screenshot", "Video", "Ctrl+Shift+S"),
        // Ctrl+Alt+S was the suggestion, but ShortcutGesture rejects Alt combinations on purpose, so the manager uses Ctrl+Shift+G (G for gallery).
        new("ScreenshotManager", "Open Screenshot Manager", "Video", "Ctrl+Shift+G"),
        new("ToggleControls", "Hide / show the control bar", "Video", "C"),
        new("SeekForwardShort", "Seek forward (short)", "Playback", "Shift+Right"),
        new("SeekBackwardShort", "Seek backward (short)", "Playback", "Shift+Left"),
        // VLC-style extras. Added last so a key already saved for another action is never taken over.
        new("SpeedUp", "Faster", "Playback", "OemCloseBrackets"),
        new("SpeedDown", "Slower", "Playback", "OemOpenBrackets"),
        new("SpeedNormal", "Normal speed", "Playback", "OemPlus"),
        new("SeekForwardLong", "Seek forward 1 minute", "Playback", "Ctrl+Shift+Right"),
        new("SeekBackwardLong", "Seek backward 1 minute", "Playback", "Ctrl+Shift+Left"),
        new("NextFrame", "Next frame", "Playback", "E"),
        new("ShowPosition", "Show position", "Playback", "T"),
        new("Shuffle", "Shuffle on / off", "Playback", "R"),
        new("Repeat", "Repeat mode", "Playback", "L"),
        new("NextAudioDevice", "Next audio device", "Audio", "Shift+A"),
        new("PrevSubtitle", "Previous subtitle track", "Subtitles", "Shift+V"),
        new("CycleAspect", "Cycle aspect ratio", "Video", "A"),
        new("CycleCrop", "Cycle crop", "Video", "Shift+C"),
        new("CycleZoom", "Cycle zoom", "Video", "Z"),
        new("ToggleDeinterlace", "Deinterlace on / off", "Video", "D"),
        new("Quit", "Quit VEXORA", "General", "Ctrl+Q"),
        // Phase 7H. Added last so a key already saved for another action is never taken over.
        new("LoopSetA", "A-B repeat: set A", "Playback", "Shift+OemOpenBrackets"),
        new("LoopSetB", "A-B repeat: set B", "Playback", "Shift+OemCloseBrackets"),
        new("LoopClear", "A-B repeat: clear", "Playback", "Shift+L"),
        // Phase 7I.
        new("MiniPlayer", "Floating mini player", "Video", "Ctrl+M"),
    };

    public static ShortcutAction? Find(string id) => All.FirstOrDefault(a => a.Id == id);
}

public static class ShortcutGesture
{
    // Key names are WPF System.Windows.Input.Key names so the app can parse them directly.
    private static readonly HashSet<string> AllowedKeys = BuildKeys();

    private static HashSet<string> BuildKeys()
    {
        var s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) s.Add(c.ToString());
        for (int i = 0; i <= 9; i++) s.Add("D" + i);
        for (int i = 1; i <= 12; i++) s.Add("F" + i);
        foreach (var k in new[] { "Space", "Left", "Right", "Up", "Down", "Home", "End", "PageUp", "PageDown", "OemPlus", "OemMinus", "OemComma", "OemPeriod", "OemOpenBrackets", "OemCloseBrackets" }) s.Add(k);
        return s;
    }

    /// <summary>Checks a gesture such as "ctrl + o" and returns it in canonical form ("Ctrl+O").</summary>
    public static bool TryNormalize(string? text, out string normalized, out string error)
    {
        normalized = ""; error = "";
        if (string.IsNullOrWhiteSpace(text)) { error = "No key was pressed."; return false; }
        bool ctrl = false, shift = false; string? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0) { error = "That is not a valid key combination."; return false; }
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": ctrl = true; break;
                case "shift": shift = true; break;
                case "alt": error = "Alt combinations are reserved for the menu access keys."; return false;
                case "win": case "windows": error = "Windows-key combinations are reserved by Windows."; return false;
                default:
                    if (key != null) { error = "Use one main key plus optional Ctrl or Shift."; return false; }
                    key = raw; break;
            }
        }
        if (key == null) { error = "Press a main key, not only Ctrl or Shift."; return false; }
        if (!AllowedKeys.TryGetValue(key, out var canonical)) { error = $"The key \"{key}\" can't be used as a shortcut."; return false; }
        normalized = (ctrl ? "Ctrl+" : "") + (shift ? "Shift+" : "") + canonical;
        return true;
    }

    /// <summary>Human-friendly text for a canonical gesture. Empty string when unassigned.</summary>
    public static string Display(string? normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return "";
        var parts = normalized.Split('+');
        parts[^1] = parts[^1] switch
        {
            "OemPlus" => "+", "OemMinus" => "-", "OemComma" => ",", "OemPeriod" => ".",
            "OemOpenBrackets" => "[", "OemCloseBrackets" => "]",
            "PageUp" => "Page Up", "PageDown" => "Page Down",
            var k when k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1]) => k[1].ToString(),
            var k => k
        };
        return string.Join("+", parts);
    }
}

public sealed class ShortcutSettings
{
    /// <summary>Action id to canonical gesture. A present-but-empty value means "deliberately unassigned".</summary>
    public Dictionary<string, string> Bindings { get; set; } = new();

    public string Get(string id) =>
        Bindings != null && Bindings.TryGetValue(id, out var g) ? g : ShortcutActions.Find(id)?.Default ?? "";

    public ShortcutSettings Sanitize()
    {
        var clean = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var src = Bindings ?? new Dictionary<string, string>();
        foreach (var a in ShortcutActions.All)
        {
            string g;
            if (src.TryGetValue(a.Id, out var raw))
            {
                if (string.IsNullOrWhiteSpace(raw)) g = "";
                else if (ShortcutGesture.TryNormalize(raw, out var n, out _)) g = n;
                else g = a.Default;                       // unreadable value: back to the default
            }
            else g = a.Default;
            if (g.Length > 0 && !used.Add(g)) g = "";     // never let two actions share one key
            clean[a.Id] = g;
        }
        Bindings = clean;
        return this;
    }
}

// ---------------------------------------------------------------------------------------------
// Session state (not a preference): window layout, last media and resume positions.
// Kept separate so "reset preferences" and backups never touch it.
// ---------------------------------------------------------------------------------------------

public sealed class WindowBounds
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    public bool IsValid() =>
        double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && double.IsFinite(Height)
        && Width >= 300 && Height >= 200 && Width <= 20000 && Height <= 20000 && Math.Abs(Left) < 100000 && Math.Abs(Top) < 100000;
}

public sealed class ResumePoint
{
    public string Path { get; set; } = "";
    public double Position { get; set; }     // 0..1 of the media length (kept for compatibility and as a fallback)
    public long TimeMs { get; set; }         // the exact playback time: the preferred resume target
    public DateTime SavedAt { get; set; }    // when this record was last written

    // Phase 3C. Older settings files have none of these: they load as 0 / default and are interpreted safely.
    public long DurationMs { get; set; }               // media length when it was saved (0 = unknown)
    public DateTime LastPlayedAt { get; set; }         // when the file was last watched
    public long FileSize { get; set; }                 // file size in bytes when saved (0 = unknown)
    public long FileModifiedUtcTicks { get; set; }     // last-write time (UTC ticks) when saved (0 = unknown)
    public bool Completed { get; set; }                // watched to the completion threshold (or marked as finished)
}

public sealed class SessionState
{
    public const int MaxResumePoints = 100;

    public string? LastMediaPath { get; set; }
    public bool PanelVisible { get; set; }
    public int PanelTab { get; set; }
    /// <summary>Phase 7E. The volume last chosen with the player controls (0-400, or 0-800 with Extra Loud); null until one is chosen.</summary>
    public int? Volume { get; set; }
    public bool ExtraLoud { get; set; }
    public WindowBounds? Window { get; set; }
    public WindowBounds? PreferencesWindow { get; set; }
    public WindowBounds? MiniPlayerWindow { get; set; }
    public List<ResumePoint> ResumePoints { get; set; } = new();

    /// <summary>Phase 3B. Bookmarks are application data, not preferences: "reset preferences" and backup import never touch this list.</summary>
    public List<Bookmark> Bookmarks { get; set; } = new();

    /// <summary>Highest valid side-panel tab index (Playlist, Library, Recent, Queue, Bookmarks, Continue Watching). New tabs are only ever appended, so saved indices keep their meaning.</summary>
    public const int MaxPanelTab = 5;

    /// <summary>The bookmarks of one media file, oldest position first.</summary>
    public List<Bookmark> BookmarksFor(string path)
    {
        var n = BookmarkRules.NormalizePath(path);
        return Bookmarks.Where(b => string.Equals(b.Path, n, StringComparison.OrdinalIgnoreCase)).OrderBy(b => b.TimeMs).ThenBy(b => b.Created).ToList();
    }

    /// <summary>Adds a bookmark. Returns null with a reason when it is refused (no path, bad time, duplicate position, limits).</summary>
    public Bookmark? AddBookmark(string path, long timeMs, string? name, string? note, out string error)
    {
        error = "";
        var n = BookmarkRules.NormalizePath(path);
        if (n.Length == 0) { error = "No media is open."; return null; }
        if (timeMs < 0 || timeMs > BookmarkRules.MaxTimeMs) { error = "That position is not valid."; return null; }
        var mine = BookmarksFor(n);
        if (mine.Count >= BookmarkRules.MaxPerMedia) { error = $"This media already has the maximum of {BookmarkRules.MaxPerMedia} bookmarks."; return null; }
        if (Bookmarks.Count >= BookmarkRules.MaxTotal) { error = $"The maximum of {BookmarkRules.MaxTotal} bookmarks is reached."; return null; }
        var near = mine.FirstOrDefault(b => Math.Abs(b.TimeMs - timeMs) < BookmarkRules.DuplicateWindowMs);
        if (near != null) { error = $"There is already a bookmark here: {TimeFormat.Format(near.TimeMs)} - {near.Name}"; return null; }
        var clean = BookmarkRules.CleanText(name, BookmarkRules.MaxName, false);
        var b = new Bookmark
        {
            Path = n, TimeMs = timeMs,
            Name = clean.Length > 0 ? clean : BookmarkRules.DefaultName(mine),
            Note = BookmarkRules.CleanText(note, BookmarkRules.MaxNote, true),
            Created = DateTime.Now, Modified = DateTime.Now,
        };
        Bookmarks.Add(b);
        return b;
    }

    public bool UpdateBookmark(string id, string? name, string? note)
    {
        var b = Bookmarks.FirstOrDefault(x => x.Id == id);
        if (b == null) return false;
        var clean = BookmarkRules.CleanText(name, BookmarkRules.MaxName, false);
        b.Name = clean.Length > 0 ? clean : BookmarkRules.DefaultName(BookmarksFor(b.Path).Where(x => x.Id != id));
        b.Note = BookmarkRules.CleanText(note, BookmarkRules.MaxNote, true);
        b.Modified = DateTime.Now;
        return true;
    }

    public bool RemoveBookmark(string id) => Bookmarks.RemoveAll(b => b.Id == id) > 0;

    /// <summary>Removes every bookmark of one media file and returns how many were removed.</summary>
    public int ClearBookmarks(string path)
    {
        var n = BookmarkRules.NormalizePath(path);
        return Bookmarks.RemoveAll(b => string.Equals(b.Path, n, StringComparison.OrdinalIgnoreCase));
    }

    // ---- Phase 3C: resume records. One record per media file, matched by normalised absolute path (case-insensitive). ----

    public ResumePoint? FindResume(string path)
    {
        var n = ResumeRules.NormalizePath(path);
        return n.Length == 0 ? null : ResumePoints.FirstOrDefault(r => string.Equals(r.Path, n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Forgets the saved position of one file. Bookmarks and history are not touched. Returns true if a record existed.</summary>
    public bool ClearResume(string path)
    {
        var n = ResumeRules.NormalizePath(path);
        return n.Length > 0 && ResumePoints.RemoveAll(r => string.Equals(r.Path, n, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    /// <summary>Forgets every saved position (and completion mark). Returns how many records were removed.</summary>
    public int ClearAllResume()
    {
        int n = ResumePoints.Count;
        ResumePoints.Clear();
        return n;
    }

    /// <summary>Unfinished media with a usable position, most recently watched first.</summary>
    public List<ResumePoint> ContinueWatching() =>
        ResumePoints.Where(r => !r.Completed).OrderByDescending(r => r.LastPlayedAt).ToList();

    /// <summary>
    /// Stores where playback is. See <see cref="ResumeRules.Classify"/>: too early, too short or an unconfirmed position near the end
    /// is ignored (the previous record stays as it was); a position at the completion threshold marks the file as completed.
    /// Returns Unchanged when the stored record already matches closely enough, so the caller can skip a disk write.
    /// </summary>
    public CheckpointOutcome Checkpoint(string path, long timeMs, long durationMs, FileFingerprint? file, int completionPercent, bool naturalProgress, bool ended, DateTime now)
    {
        var n = ResumeRules.NormalizePath(path);
        if (n.Length == 0) return CheckpointOutcome.Ignored;
        var kind = ResumeRules.Classify(timeMs, durationMs, completionPercent, naturalProgress, ended);
        if (kind == CheckpointKind.Ignore) return CheckpointOutcome.Ignored;
        var old = FindResume(n);
        bool done = kind == CheckpointKind.Complete;
        bool sameFile = old != null && old.FileSize == (file?.Size ?? 0) && old.FileModifiedUtcTicks == (file?.ModifiedUtcTicks ?? 0);
        if (old != null && old.Completed == done && old.DurationMs == durationMs && sameFile
            && (done || Math.Abs(old.TimeMs - timeMs) < ResumeRules.MinChangeMs)) return CheckpointOutcome.Unchanged;
        if (old != null) ResumePoints.Remove(old);
        ResumePoints.Insert(0, new ResumePoint
        {
            Path = n, TimeMs = timeMs, DurationMs = durationMs,
            Position = done ? 1 : Math.Clamp(timeMs / (double)durationMs, 0, 1),
            SavedAt = now, LastPlayedAt = now, Completed = done,
            FileSize = file?.Size ?? 0, FileModifiedUtcTicks = file?.ModifiedUtcTicks ?? 0,
        });
        PruneResume();
        return done ? CheckpointOutcome.Completed : CheckpointOutcome.Saved;
    }

    /// <summary>Marks a file as watched. It leaves Continue Watching and will not resume. Bookmarks are kept. Returns false if there is no record.</summary>
    public bool MarkFinished(string path, long durationMs, DateTime now)
    {
        var r = FindResume(path);
        if (r == null) return false;
        r.Completed = true; r.Position = 1; r.SavedAt = now;
        if (durationMs > 0) r.DurationMs = durationMs;
        return true;
    }

    /// <summary>Keeps at most <see cref="MaxResumePoints"/> records: finished ones go first, then the oldest.</summary>
    private void PruneResume()
    {
        while (ResumePoints.Count > MaxResumePoints)
        {
            int i = ResumePoints.FindLastIndex(r => r.Completed);
            ResumePoints.RemoveAt(i >= 0 ? i : ResumePoints.Count - 1);
        }
    }

    /// <summary>
    /// Repairs resume records. Older files (before Phase 3C) have only path, fraction, time and save date: they stay valid,
    /// the missing metadata stays "unknown", and nothing is replaced by a default merely because it was absent.
    /// </summary>
    private void SanitizeResume()
    {
        ResumePoints ??= new();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<ResumePoint>();
        var now = DateTime.Now;
        foreach (var r in ResumePoints)
        {
            if (r == null) continue;
            var path = ResumeRules.NormalizePath(r.Path);
            if (path.Length == 0 || !seen.Add(path)) continue;       // first (most recent) record of a file wins
            r.Path = path;
            if (!double.IsFinite(r.Position)) r.Position = 0;
            r.Position = Math.Clamp(r.Position, 0, 1);
            r.TimeMs = Math.Clamp(r.TimeMs, 0, BookmarkRules.MaxTimeMs);
            if (!r.Completed && r.Position >= 1) r.Completed = true;
            if (!r.Completed && r.TimeMs <= 0 && r.Position <= 0) { seen.Remove(path); continue; }   // nothing to resume
            r.DurationMs = r.DurationMs is > 0 and <= BookmarkRules.MaxTimeMs ? r.DurationMs : 0;
            if (r.FileSize < 0) r.FileSize = 0;
            if (r.FileModifiedUtcTicks < 0 || r.FileModifiedUtcTicks > DateTime.MaxValue.Ticks) r.FileModifiedUtcTicks = 0;
            if (r.SavedAt == default || r.SavedAt > now.AddDays(1)) r.SavedAt = r.LastPlayedAt != default && r.LastPlayedAt <= now.AddDays(1) ? r.LastPlayedAt : now;
            if (r.LastPlayedAt == default || r.LastPlayedAt > now.AddDays(1)) r.LastPlayedAt = r.SavedAt;
            clean.Add(r);
            if (clean.Count >= MaxResumePoints) break;
        }
        ResumePoints = clean;
    }

    public SessionState Sanitize()
    {
        PanelTab = Math.Clamp(PanelTab, 0, MaxPanelTab);
        if (Volume is int v) Volume = VolumeBoost.Clamp(v, ExtraLoud);
        if (Window != null && !Window.IsValid()) Window = null;
        if (PreferencesWindow != null && !PreferencesWindow.IsValid()) PreferencesWindow = null;
        if (MiniPlayerWindow != null && !MiniPlayerWindow.IsValid()) MiniPlayerWindow = null;
        if (string.IsNullOrWhiteSpace(LastMediaPath)) LastMediaPath = null;
        SanitizeResume();
        SanitizeBookmarks();
        return this;
    }

    /// <summary>Drops damaged records and repairs the rest. Older files have no Bookmarks property at all and simply get an empty list.</summary>
    private void SanitizeBookmarks()
    {
        Bookmarks ??= new();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var positions = new HashSet<(string, long)>();
        var perMedia = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<Bookmark>();
        var now = DateTime.Now;
        foreach (var b in Bookmarks)
        {
            if (b == null || clean.Count >= BookmarkRules.MaxTotal) continue;
            var path = BookmarkRules.NormalizePath(b.Path);
            if (path.Length == 0 || b.TimeMs < 0 || b.TimeMs > BookmarkRules.MaxTimeMs) continue;
            if (!positions.Add((path.ToLowerInvariant(), b.TimeMs))) continue;
            perMedia.TryGetValue(path, out int count);
            if (count >= BookmarkRules.MaxPerMedia) continue;
            perMedia[path] = count + 1;
            b.Path = path;
            if (string.IsNullOrWhiteSpace(b.Id) || b.Id.Length > 64 || !ids.Add(b.Id)) { b.Id = Guid.NewGuid().ToString("N"); ids.Add(b.Id); }
            var name = BookmarkRules.CleanText(b.Name, BookmarkRules.MaxName, false);
            b.Name = name.Length > 0 ? name : "Bookmark";
            b.Note = BookmarkRules.CleanText(b.Note, BookmarkRules.MaxNote, true);
            if (b.Created == default || b.Created > now.AddDays(1)) b.Created = now;
            if (b.Modified == default || b.Modified > now.AddDays(1) || b.Modified < b.Created) b.Modified = b.Created;
            clean.Add(b);
        }
        Bookmarks = clean;
    }
}

// ---------------------------------------------------------------------------------------------
// Backup file: a small envelope so an import can be validated before it replaces anything.
// ---------------------------------------------------------------------------------------------

public static class PreferencesBackup
{
    public const string FormatId = "VEXORA-preferences";
    private const int MaxBytes = 1_000_000;
    private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    public sealed class Payload
    {
        public GeneralSettings? General { get; set; }
        public AppearanceSettings? Appearance { get; set; }
        public PlaybackSettings? Playback { get; set; }
        public LibrarySettings? Library { get; set; }
        public PlaylistSettings? Playlist { get; set; }
        public ShortcutSettings? Shortcuts { get; set; }
        public EqSettings? Eq { get; set; }
        public SubtitleStyle? Subtitle { get; set; }
        public string? AudioDevice { get; set; }
        public VideoSettings? Video { get; set; }
        public ReminderSettings? Reminders { get; set; }          // Phase 3A; absent in older backups
        public AudioMixerSettings? AudioMixer { get; set; }       // Phase 7N; absent in older backups
    }

    public sealed class Envelope
    {
        public string? Format { get; set; }
        public int SchemaVersion { get; set; }
        public DateTime? ExportedAt { get; set; }
        public string? AppVersion { get; set; }
        public Payload? Preferences { get; set; }
    }

    public static string Export(AppSettings s, string appVersion) => JsonSerializer.Serialize(new Envelope
    {
        Format = FormatId,
        SchemaVersion = AppSettings.CurrentVersion,
        ExportedAt = DateTime.Now,
        AppVersion = appVersion,
        Preferences = new Payload
        {
            General = s.General, Appearance = s.Appearance, Playback = s.Playback, Library = s.Library, Playlist = s.Playlist,
            Shortcuts = s.Shortcuts, Eq = s.Eq, Subtitle = s.Subtitle, AudioDevice = s.AudioDevice, Video = s.Video, Reminders = s.Reminders, AudioMixer = s.AudioMixer
        }
    }, Opt);

    /// <summary>
    /// Validates a backup and, if it is good, returns the settings it would produce (current settings with the backup layered on top).
    /// Nothing is applied here. Session data and anything missing from the backup stay as they are.
    /// </summary>
    public static bool TryImport(string json, AppSettings current, out AppSettings? result, out string error, out bool adjusted)
    {
        result = null; error = ""; adjusted = false;
        if (string.IsNullOrWhiteSpace(json)) { error = "The file is empty."; return false; }
        if (json.Length > MaxBytes) { error = "The file is too large to be a VEXORA preferences backup."; return false; }
        Envelope? env;
        try { env = JsonSerializer.Deserialize<Envelope>(json, Opt); }
        catch (JsonException ex) { error = "The file is not a valid preferences backup. " + ex.Message; return false; }
        if (env == null || env.Format != FormatId) { error = "This file is not a VEXORA preferences backup."; return false; }
        if (env.SchemaVersion < 1) { error = "The backup has an invalid version number."; return false; }
        if (env.SchemaVersion > AppSettings.CurrentVersion) { error = "This backup was created by a newer version of VEXORA. Update VEXORA to import it."; return false; }
        var p = env.Preferences;
        if (p == null || (p.General == null && p.Appearance == null && p.Playback == null && p.Library == null && p.Playlist == null
                          && p.Shortcuts == null && p.Eq == null && p.Subtitle == null && p.Video == null && p.AudioMixer == null))
        { error = "The backup does not contain any preferences."; return false; }

        var s = current.Clone();
        if (p.General != null) s.General = p.General;
        if (p.Appearance != null) s.Appearance = p.Appearance;
        if (p.Playback != null) s.Playback = p.Playback;
        if (p.Library != null) s.Library = p.Library;
        if (p.Playlist != null) s.Playlist = p.Playlist;
        if (p.Shortcuts != null) s.Shortcuts = p.Shortcuts;
        if (p.Eq != null) s.Eq = p.Eq;
        if (p.Subtitle != null) s.Subtitle = p.Subtitle;
        if (p.Video != null) s.Video = p.Video;
        if (p.Reminders != null) s.Reminders = p.Reminders;
        if (p.AudioMixer != null) s.AudioMixer = p.AudioMixer;
        if (p.Eq != null || p.Subtitle != null) s.AudioDevice = p.AudioDevice;   // a full export carries the output device too

        string before = JsonSerializer.Serialize(s, Opt);
        s.Sanitize();
        adjusted = before != JsonSerializer.Serialize(s, Opt);
        result = s;
        return true;
    }
}
