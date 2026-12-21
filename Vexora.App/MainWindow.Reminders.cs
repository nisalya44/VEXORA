using System.Windows;
using Vexora.Core;
namespace Vexora.App;

public partial class MainWindow
{
    private ReminderService? _reminders;
    private NotificationCenterWindow? _centerWin;

    private void StartReminders()
    {
        if (_reminders != null) return;
        _reminders = new ReminderService(_settings.DataDirectory, Epg, _settings,
            new ReminderActions(WatchReminderChannel, OpenReminderProgramme, OpenReminderInManager, OpenNotificationCenter));
        Epg.Reminders = _reminders;
        _ = _reminders.StartAsync();
    }

    private void StopReminders()
    {
        _centerWin?.Close();
        _reminders?.Dispose();
    }

    private void ShowNotificationCenter(object s, RoutedEventArgs e) => OpenNotificationCenter();

    private void OpenNotificationCenter()
    {
        if (_reminders == null) return;
        if (_centerWin == null)
        {
            _centerWin = new NotificationCenterWindow(_reminders) { Owner = this };
            _centerWin.Closed += (_, _) => _centerWin = null;
            _centerWin.Show();
        }
        else if (_centerWin.WindowState == WindowState.Minimized) _centerWin.WindowState = WindowState.Normal;
        _centerWin.Activate();
    }

    /// <summary>The saved IPTV channel if it is still there, else whatever the guide mapping now points at.</summary>
    private async Task<IptvChannel?> ChannelFor(ScheduledItem item)
    {
        var data = await Epg.GetAsync();
        var row = data.Rows.FirstOrDefault(r => r.Channel.Id == item.IptvChannelId && !r.Channel.Missing)
            ?? data.Rows.FirstOrDefault(r => !r.Channel.Missing && r.Key is { } k && k.SourceId == item.SourceId
                && string.Equals(k.XmlTvId, item.XmlTvId, StringComparison.OrdinalIgnoreCase));
        if (row == null) ReminderService.Tell($"“{item.ChannelTitle}” is no longer available in your IPTV channels.");
        return row?.Channel;
    }

    private async Task WatchReminderChannel(ScheduledItem item)
    {
        if (await ChannelFor(item) is not { } c) return;
        if (MediaSource.IsNetwork(c.Url)) _vm.OpenStream(c.Url, c.DisplayTitle); else _vm.PlayPath(c.Url);
    }

    private void OpenReminderProgramme(ScheduledItem item) => OpenTvGuide().ShowSaved(item);

    private async Task OpenReminderInManager(ScheduledItem item)
    {
        if (await ChannelFor(item) is not { } c) return;
        ShowIptvManager(this, new RoutedEventArgs());
        await _iptvWin!.SelectChannelAsync(c.Id);
    }
}
