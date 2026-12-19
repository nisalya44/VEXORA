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

    public int DefaultVolume { get; set; } = 80;
    public double DefaultSpeed { get; set; } = 1;
    public bool AutoplayNext { get; set; } = true;
    public bool AutoPlayOnOpen { get; set; } = true;
    public int ResumeMode { get; set; } = ResumeNever;
    public int SeekForwardSeconds { get; set; } = 10;
    public int SeekBackwardSeconds { get; set; } = 10;

    public PlaybackSettings Sanitize()
    {
        DefaultVolume = Math.Clamp(DefaultVolume, 0, 100);
        if (double.IsNaN(DefaultSpeed) || double.IsInfinity(DefaultSpeed)) DefaultSpeed = 1;
        DefaultSpeed = SpeedChoices.OrderBy(s => Math.Abs(s - DefaultSpeed)).First();
        ResumeMode = ResumeMode is >= 0 and <= 2 ? ResumeMode : ResumeNever;
        SeekForwardSeconds = Math.Clamp(SeekForwardSeconds, 1, 300);
        SeekBackwardSeconds = Math.Clamp(SeekBackwardSeconds, 1, 300);
        return this;
    }
}

public sealed class LibrarySettings
{
    public const int MissingAsk = 0, MissingStatus = 1, MissingRemove = 2;

    public bool IncludeSubfolders { get; set; } = true;
    public bool AutoRescanAtStartup { get; set; } = true;
    public bool IncludeHiddenFiles { get; set; }
    public bool IncludeExtendedFormats { get; set; }
    public int DefaultFilter { get; set; }            // 0 all, 1 video, 2 audio
    public int DefaultSort { get; set; }              // 0 A-Z, 1 Z-A
    public int MissingFileBehavior { get; set; } = MissingAsk;

    public LibrarySettings Sanitize()
    {
        DefaultFilter = DefaultFilter is >= 0 and <= 2 ? DefaultFilter : 0;
        DefaultSort = DefaultSort == 1 ? 1 : 0;
        MissingFileBehavior = MissingFileBehavior is >= 0 and <= 2 ? MissingFileBehavior : MissingAsk;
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
        foreach (var k in new[] { "Space", "Left", "Right", "Up", "Down", "Home", "End", "PageUp", "PageDown", "OemPlus", "OemMinus", "OemComma", "OemPeriod" }) s.Add(k);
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
    public double Position { get; set; }     // 0..1 of the media length
    public long TimeMs { get; set; }
    public DateTime SavedAt { get; set; }
}

public sealed class SessionState
{
    public const int MaxResumePoints = 100;

    public string? LastMediaPath { get; set; }
    public bool PanelVisible { get; set; }
    public int PanelTab { get; set; }
    public WindowBounds? Window { get; set; }
    public WindowBounds? PreferencesWindow { get; set; }
    public List<ResumePoint> ResumePoints { get; set; } = new();

    /// <summary>Phase 3B. Bookmarks are application data, not preferences: "reset preferences" and backup import never touch this list.</summary>
    public List<Bookmark> Bookmarks { get; set; } = new();

    /// <summary>Highest valid side-panel tab index (Playlist, Library, Recent, Queue, Bookmarks).</summary>
    public const int MaxPanelTab = 4;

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

    public ResumePoint? FindResume(string path) =>
        ResumePoints.FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));

    public void ClearResume(string path) =>
        ResumePoints.RemoveAll(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Stores where playback was left. Positions that are too early or almost at the end are not worth resuming and remove the entry.</summary>
    public void SetResume(string path, double position, long timeMs)
    {
        ClearResume(path);
        if (string.IsNullOrWhiteSpace(path) || timeMs < 10_000 || !(position > 0.001 && position < 0.97)) return;
        ResumePoints.Insert(0, new ResumePoint { Path = path, Position = position, TimeMs = timeMs, SavedAt = DateTime.Now });
        if (ResumePoints.Count > MaxResumePoints) ResumePoints.RemoveRange(MaxResumePoints, ResumePoints.Count - MaxResumePoints);
    }

    public SessionState Sanitize()
    {
        PanelTab = Math.Clamp(PanelTab, 0, MaxPanelTab);
        if (Window != null && !Window.IsValid()) Window = null;
        if (PreferencesWindow != null && !PreferencesWindow.IsValid()) PreferencesWindow = null;
        if (string.IsNullOrWhiteSpace(LastMediaPath)) LastMediaPath = null;
        ResumePoints ??= new();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ResumePoints = ResumePoints
            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Path) && double.IsFinite(r.Position) && r.Position > 0 && r.Position < 1 && r.TimeMs >= 0)
            .Where(r => seen.Add(r.Path))
            .Take(MaxResumePoints).ToList();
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
        public VideoSettings? Video { get; set; }          // Phase 3A; absent in older backups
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
            Shortcuts = s.Shortcuts, Eq = s.Eq, Subtitle = s.Subtitle, AudioDevice = s.AudioDevice, Video = s.Video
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
                          && p.Shortcuts == null && p.Eq == null && p.Subtitle == null && p.Video == null))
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
        if (p.Eq != null || p.Subtitle != null) s.AudioDevice = p.AudioDevice;   // a full export carries the output device too

        string before = JsonSerializer.Serialize(s, Opt);
        s.Sanitize();
        adjusted = before != JsonSerializer.Serialize(s, Opt);
        result = s;
        return true;
    }
}
