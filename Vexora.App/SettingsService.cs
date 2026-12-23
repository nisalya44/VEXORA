using System.Windows.Threading;
using Vexora.Core;
namespace Vexora.App;

/// <summary>
/// The single owner of the live <see cref="AppSettings"/>. Everything (player, playlists, library, Preferences window)
/// reads and edits <see cref="Current"/> on the UI thread, then calls <see cref="Notify"/>.
/// Saving is debounced, and writes are serialised so an older snapshot can never overwrite a newer one.
/// </summary>
public sealed class SettingsService
{
    public const string All = "All";

    private readonly ILibraryStore _store;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly SemaphoreSlim _gate = new(1);
    private long _requested, _written;

    /// <summary>The live settings. The instance is replaced only once, by <see cref="Load"/>; sections are swapped in place afterwards.</summary>
    public AppSettings Current { get; private set; } = new AppSettings().Sanitize();

    /// <summary>Raised on the UI thread with the section name ("General", "Appearance", "Playback", "Library", "Playlist", "Shortcuts") or "All".</summary>
    public event Action<string>? Changed;

    public string DataDirectory => _store.DataDirectory;

    public SettingsService(ILibraryStore store)
    {
        _store = store;
        _timer.Tick += (_, _) => { _timer.Stop(); WriteSnapshot(); };
    }

    /// <summary>Loads settings.json synchronously. Needed before the first window so the theme and window size are right from the first frame.</summary>
    public void Load()
    {
        try
        {
            // Run on the thread pool: blocking the UI thread on an async method that resumes on the UI thread would deadlock.
            Current = Task.Run(() => _store.LoadSettingsAsync()).GetAwaiter().GetResult().Sanitize();
        }
        catch { Current = new AppSettings().Sanitize(); }
    }

    public void Notify(string section)
    {
        Current.Sanitize();
        Changed?.Invoke(section);
        Save();
    }

    /// <summary>Schedules a save (about half a second after the last change).</summary>
    public void Save() { _timer.Stop(); _timer.Start(); }

    private void WriteSnapshot()
    {
        var snap = Current.Clone().Sanitize();   // copy on the UI thread; the write itself happens elsewhere
        long seq = ++_requested;
        _ = WriteAsync(snap, seq);
    }

    private async Task WriteAsync(AppSettings snap, long seq)
    {
        await _gate.WaitAsync();
        try
        {
            if (seq < _written) return;          // a newer snapshot has already been written
            await _store.SaveSettingsAsync(snap);
            _written = seq;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Writes the latest settings now and waits for it. Used when the application closes.</summary>
    public void Flush()
    {
        _timer.Stop();
        var snap = Current.Clone().Sanitize();
        long seq = ++_requested;
        try { Task.Run(() => WriteAsync(snap, seq)).Wait(); } catch { /* never block shutdown */ }
    }

    // ---- reset ----
    public void ResetSection(string section)
    {
        switch (section)
        {
            case "General": Current.General = new(); break;
            case "Appearance": Current.Appearance = new(); break;
            case "Playback": Current.Playback = new(); break;
            case "Engine": Current.Playback.Engine = new(); break;
            case "Library": Current.Library = new(); break;
            case "Playlist": Current.Playlist = new(); break;
            case "Shortcuts": Current.Shortcuts = new(); break;
            case "Video": Current.Video = new(); break;
            default: return;
        }
        Notify(section);
    }

    /// <summary>
    /// Resets every preference: all Preferences pages plus equalizer, subtitle appearance, output device and video effects.
    /// Session data (window layout, last media, resume positions) and the library, history and playlist files are not touched.
    /// </summary>
    public void ResetPreferences()
    {
        Current.General = new(); Current.Appearance = new(); Current.Playback = new();
        Current.Library = new(); Current.Playlist = new(); Current.Shortcuts = new();
        Current.Eq = new(); Current.Subtitle = new(); Current.AudioDevice = null; Current.Video = new(); Current.Reminders = new();
        Current.AudioMixer = new();
        Notify(All);
    }

    // ---- backup ----
    public string Export() => PreferencesBackup.Export(Current, AppInfo.Version);

    /// <summary>Checks a backup without applying it.</summary>
    public bool ValidateImport(string json, out AppSettings? parsed, out string error, out bool adjusted) =>
        PreferencesBackup.TryImport(json, Current, out parsed, out error, out adjusted);

    public void ApplyImport(AppSettings parsed)
    {
        Current.ApplyPreferences(parsed);
        Notify(All);
    }
}
