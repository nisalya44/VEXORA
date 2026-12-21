using System.IO;
using System.Windows;
using System.Windows.Threading;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>What the reminder screens ask the main window to do. Playback only ever starts from a user click.</summary>
public sealed record ReminderActions(Func<ScheduledItem, Task> Watch, Action<ScheduledItem> OpenProgramme, Func<ScheduledItem, Task> OpenChannel, Action ShowCenter);

/// <summary>
/// The one scheduler, owned by the main window for the life of the application. It only reads the reminder book,
/// every 15 seconds; guide data is compared with it only when the guide changes.
/// </summary>
public sealed class ReminderService : IDisposable
{
    private readonly ReminderStore _store;
    private readonly EpgContext _epg;
    private readonly SettingsService _settings;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _guideChanged = new() { Interval = TimeSpan.FromSeconds(1) };
    private NotificationPopup? _popup;
    private bool _ticking, _disposed;

    public ReminderService(string dataDirectory, EpgContext epg, SettingsService settings, ReminderActions actions)
    {
        _store = new ReminderStore(dataDirectory);
        _epg = epg; _settings = settings; Actions = actions;
        _timer.Tick += async (_, _) => await TickAsync();
        _guideChanged.Tick += async (_, _) => { _guideChanged.Stop(); await Guard(ReconcileAsync); };
        epg.Store.Changed += OnGuideChanged;
    }

    public ReminderActions Actions { get; }
    public ReminderSettings Options => _settings.Current.Reminders;
    public SettingsService Settings => _settings;
    /// <summary>A copy for the screens to read. Replaced after every change.</summary>
    public ProgrammeBook Book { get; private set; } = new();
    public event Action? Changed;
    public TimeZoneInfo Zone => ReminderText.Zone(_epg.Store.TimeZoneId);
    public string At(DateTime utc) => ReminderText.At(utc, Zone);

    public async Task StartAsync()
    {
        await Guard(async () =>
        {
            await ReloadAsync();
            if (Book.Watchlist.Count + Book.Reminders.Count > 0) { await _epg.Store.LoadAsync(); await ReconcileAsync(); }
        });
        if (_disposed) return;
        await TickAsync();
        _timer.Start();
    }

    private void OnGuideChanged() => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        if (_disposed) return;
        _guideChanged.Stop(); _guideChanged.Start();
        Changed?.Invoke();                                  // the timezone may have changed: redraw times only
    });

    private async Task ReloadAsync()
    {
        Book = await _store.SnapshotAsync();
        if (!_disposed) Changed?.Invoke();
    }

    private async Task ReconcileAsync()
    {
        if (Book.Watchlist.Count + Book.Reminders.Count == 0) return;
        await _epg.Store.LoadAsync();
        var guides = _epg.Store.EnabledData();
        var sources = _epg.Store.Sources.Select(s => s.Id).ToHashSet();
        if (await Task.Run(() => _store.UpdateAsync(b => { var changed = b.Reconcile(guides, sources, DateTime.UtcNow); return (changed, changed); })))
            await ReloadAsync();
    }

    private async Task TickAsync()
    {
        if (_ticking || _disposed || !Options.Enabled) return;
        _ticking = true;
        await Guard(async () =>
        {
            var (grace, retention) = (Options.MissedGraceMinutes, Options.RetentionDays);
            // Saved as delivered before anything is shown, so a restart cannot show it again.
            var notices = await _store.UpdateAsync(b =>
            {
                var now = DateTime.UtcNow;
                var due = b.TakeDue(now, grace);
                bool purged = b.Purge(now, retention);
                return (due, due.Count > 0 || purged);
            });
            await ReloadIfNeededAsync(notices.Count > 0);
            if (notices.Count > 0 && Options.InAppNotifications && !_disposed) Show(notices);
        });
        _ticking = false;
    }

    private Task ReloadIfNeededAsync(bool needed) => needed ? ReloadAsync() : Task.CompletedTask;

    private void Show(IReadOnlyList<ReminderNotice> notices)
    {
        if (_popup == null)
        {
            _popup = new NotificationPopup(this);
            _popup.Closed += (_, _) => _popup = null;
        }
        _popup.Enqueue(notices);
        if (!_popup.IsVisible) _popup.Show();
    }

    /// <summary>Applies one user decision, saves it and refreshes the screens. Problems are shown as a message.</summary>
    public async Task<bool> ChangeAsync(Action<ProgrammeBook> change)
    {
        bool ok = false;
        await Guard(async () =>
        {
            await _store.UpdateAsync(change);
            await ReloadAsync();
            ok = true;
            if (_store.SaveFailed) throw new InvalidOperationException("The change could not be saved to disk. It will be lost when VEXORA closes.");
        }, tell: true);
        return ok;
    }

    public static void Tell(string message) => MessageBox.Show(message, "VEXORA reminders");

    // Exception text can contain addresses or paths, so only our own messages are shown.
    private static async Task Guard(Func<Task> work, bool tell = false)
    {
        try { await work(); }
        catch (Exception ex)
        {
            if (tell) Tell(ex is InvalidOperationException ? ex.Message : "That did not work.");
            else System.Diagnostics.Trace.TraceWarning("VEXORA reminders: " + ex.GetType().Name);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop(); _guideChanged.Stop();
        _epg.Store.Changed -= OnGuideChanged;
        _popup?.Close();
    }
}
