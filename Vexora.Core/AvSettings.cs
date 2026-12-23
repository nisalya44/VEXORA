using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vexora.Core;

public record TrackInfo(int Id, string Name);
public record AudioDeviceInfo(string Id, string Name);

public class EqSettings
{
    public const int BandCount = 10;
    public bool Enabled { get; set; }
    public int Preset { get; set; } = -1;          // index into LibVLC's built-in presets, -1 = flat / custom
    public float Preamp { get; set; }
    public float[] Gains { get; set; } = new float[BandCount];

    public EqSettings Clone() => new() { Enabled = Enabled, Preset = Preset, Preamp = Preamp, Gains = (float[])Gains.Clone() };
}

public class SubtitleStyle
{
    public int FontSize { get; set; }                // pixels, 0 = automatic
    public string Color { get; set; } = "#FFFFFF";   // #RRGGBB
    public bool Bold { get; set; }
    public int Outline { get; set; } = 4;            // 0 none, 2 thin, 4 normal, 6 thick
    public bool Shadow { get; set; }
    public int BackgroundOpacity { get; set; }       // 0 = no background box, 255 = solid black
    public int Margin { get; set; }                  // extra distance from the bottom edge, pixels

    public SubtitleStyle Clone() => (SubtitleStyle)MemberwiseClone();
}

public class AppSettings
{
    /// <summary>Settings file format. 0 = a Phase 2D file (no version stored), 2 = Phase 2E, 3 = Phase 3A (adds "Video"), 4 = Phase 3B (adds Session.Bookmarks), 5 = Phase 3C (resume records gain duration, file metadata and completion; Playback gains CompletionPercent and KeepResumeOnStop). New fields only ever get defaults, so older files keep loading.</summary>
    public const int CurrentVersion = 5;
    private static readonly JsonSerializerOptions CloneOptions = new();

    public int SchemaVersion { get; set; }
    public string? AudioDevice { get; set; }
    public EqSettings Eq { get; set; } = new();
    public SubtitleStyle Subtitle { get; set; } = new();

    // Phase 2E
    public GeneralSettings General { get; set; } = new();
    public AppearanceSettings Appearance { get; set; } = new();
    public PlaybackSettings Playback { get; set; } = new();
    public LibrarySettings Library { get; set; } = new();
    public PlaylistSettings Playlist { get; set; } = new();
    public ShortcutSettings Shortcuts { get; set; } = new();
    public SessionState Session { get; set; } = new();

    // Phase 4E
    public ReminderSettings Reminders { get; set; } = new();

    // Phase 7N
    public AudioMixerSettings AudioMixer { get; set; } = new();

    // Phase 3A
    public VideoSettings Video { get; set; } = new();

    /// <summary>Replaces anything missing or out of range with defaults so a damaged file can never break playback.</summary>
    public AppSettings Sanitize()
    {
        Eq ??= new EqSettings();
        Subtitle ??= new SubtitleStyle();
        if (Eq.Gains == null || Eq.Gains.Length != EqSettings.BandCount) Eq.Gains = new float[EqSettings.BandCount];
        for (int i = 0; i < Eq.Gains.Length; i++) Eq.Gains[i] = Clean(Eq.Gains[i]);
        Eq.Preamp = Clean(Eq.Preamp);
        if (Eq.Preset < -1 || Eq.Preset > 1000) Eq.Preset = -1;
        var s = Subtitle;
        s.FontSize = Math.Clamp(s.FontSize, 0, 120);
        if (s.Color == null || !Regex.IsMatch(s.Color, "^#[0-9A-Fa-f]{6}$")) s.Color = "#FFFFFF";
        s.Outline = s.Outline is 0 or 2 or 4 or 6 ? s.Outline : 4;
        s.BackgroundOpacity = Math.Clamp(s.BackgroundOpacity, 0, 255);
        s.Margin = Math.Clamp(s.Margin, 0, 400);
        if (string.IsNullOrWhiteSpace(AudioDevice)) AudioDevice = null;

        General = (General ?? new()).Sanitize();
        Appearance = (Appearance ?? new()).Sanitize();
        Playback = (Playback ?? new()).Sanitize();
        Library = (Library ?? new()).Sanitize();
        Playlist = (Playlist ?? new()).Sanitize();
        Shortcuts = (Shortcuts ?? new()).Sanitize();
        Session = (Session ?? new()).Sanitize();
        Video = (Video ?? new()).Sanitize();
        AudioMixer = (AudioMixer ?? new()).Sanitize();
        Reminders = (Reminders ?? new()).Sanitize();

        // Migration: a Phase 2D file has no version and none of the new sections; they simply keep their defaults.
        if (SchemaVersion < CurrentVersion) SchemaVersion = CurrentVersion;
        return this;
    }

    /// <summary>Deep copy, so a snapshot can be written on another thread while the UI keeps changing the live object.</summary>
    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, CloneOptions), CloneOptions) ?? new AppSettings();

    /// <summary>Copies every preference from <paramref name="o"/> into this instance in place (so components holding this object stay valid). Session data is left alone.</summary>
    public void ApplyPreferences(AppSettings o)
    {
        General = o.General; Appearance = o.Appearance; Playback = o.Playback; Library = o.Library; Playlist = o.Playlist; Shortcuts = o.Shortcuts;
        Eq = o.Eq; Subtitle = o.Subtitle; AudioDevice = o.AudioDevice; Video = o.Video; Reminders = o.Reminders; AudioMixer = o.AudioMixer;
    }

    private static float Clean(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0 : Math.Clamp(v, -20f, 20f);
}
