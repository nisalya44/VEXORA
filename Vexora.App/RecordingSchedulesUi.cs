using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Drives the scheduler and shows its dialogs. The rules live in Vexora.Core.</summary>
public sealed class RecordingSchedules : IDisposable
{
    private const string Caption = "Scheduled Recordings";
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly EpgContext _epg;
    private readonly IRecorder _recorder;
    private Window? _list;
    public RecordingScheduler Scheduler { get; }
    public int Upcoming => Scheduler.Items.Count(i => i.Status == ScheduleStatus.Scheduled);

    public RecordingSchedules(string directory, EpgContext epg, IRecorder recorder)
    {
        _epg = epg; _recorder = recorder;
        var store = new RecordingScheduleStore(directory);
        Scheduler = new RecordingScheduler(recorder, Resolve, store.Load(), items =>
        {
            try { store.Save(items); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
            { MessageBox.Show("The recording schedule could not be saved.", Caption); }
        });
        _timer.Tick += async (_, _) => await Scheduler.TickAsync(DateTime.UtcNow);
        _timer.Start();
    }

    private async Task<string?> Resolve(ScheduledRecording r)
    {
        try
        {
            var channels = (await _epg.Iptv.SnapshotAsync()).SelectMany(p => p.Channels).ToList();   // current URLs, not the guide cache
            var rows = (await _epg.GetAsync()).Rows;
            return RecordingChannels.Resolve(r, channels, rows.Select(x => (x.Channel, x.Key)));
        }
        catch (Exception) { return null; }
    }

    private string At(DateTime utc)
    {
        return ReminderText.At(DateTime.SpecifyKind(utc, DateTimeKind.Utc), ReminderText.Zone(_epg.Store.TimeZoneId));
    }

    public void Schedule(Window owner, ProgrammeRef p)
    {
        var (item, error) = Scheduler.Add(p, DateTime.UtcNow);
        if (item == null) { MessageBox.Show(owner, error, Caption); return; }
        var clash = Scheduler.ConflictsWith(item);
        var text = $"Scheduled \"{item.Title}\", {At(item.StartUtc)} to {At(item.StopUtc)}.\n\nVEXORA must stay open and the PC awake.";
        if (clash.Count > 0)
            text += "\n\nCONFLICT, only one recording can run at a time:\n" + string.Join("\n", clash.Select(c => $"• {c.Title} ({At(c.StartUtc)} – {At(c.StopUtc)})"))
                + "\nThe earlier programme records first. Cancel one in Scheduled Recordings.";
        if (_recorder.Busy && item.StartUtc <= DateTime.UtcNow && !Scheduler.Items.Any(i => i.Status == ScheduleStatus.Recording))
            text += "\n\nCONFLICT: a manual recording is running. This one waits until you stop it.";
        MessageBox.Show(owner, text, Caption);
    }

    public void ShowList(Window owner)
    {
        if (_list != null) { _list.Activate(); return; }
        var panel = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Title = Caption, Owner = owner, Width = 620, Height = 460, Content = new ScrollViewer { Content = panel } };
        _list = window;
        window.SetResourceReference(Control.BackgroundProperty, "Bg");
        window.SetResourceReference(Control.ForegroundProperty, "Text");
        void Fill()
        {
            panel.Children.Clear();
            panel.Children.Add(new TextBlock { Text = "VEXORA must be running and the PC awake. Nothing records while it is closed.", TextWrapping = TextWrapping.Wrap });
            foreach (var r in Scheduler.Items.OrderByDescending(i => i.Pending).ThenBy(i => i.StartUtc))
            {
                var clash = r.Status == ScheduleStatus.Scheduled ? Scheduler.ConflictsWith(r) : [];
                var status = clash.Count > 0 || (r.Pending && r.Note.StartsWith("Conflict")) ? "Conflict" : r.Status.ToString();
                var note = clash.Count > 0 ? "Overlaps: " + string.Join(", ", clash.Select(c => c.Title)) + ". " + r.Note : r.Note;
                panel.Children.Add(new TextBlock { Margin = new Thickness(0, 14, 0, 4), TextWrapping = TextWrapping.Wrap,
                    Text = $"{r.Title}  ·  {r.ChannelTitle}\n{At(r.StartUtc)} – {At(r.StopUtc)}  ·  {status}\n{note}".TrimEnd() });
                if (!r.Pending) continue;
                var cancel = new Button { Content = r.Status == ScheduleStatus.Recording ? "Stop and cancel" : "Cancel recording", HorizontalAlignment = HorizontalAlignment.Left };
                cancel.SetResourceReference(FrameworkElement.StyleProperty, "PillButton");
                cancel.Click += async (_, _) => await Scheduler.CancelAsync(r.Id);
                panel.Children.Add(cancel);
            }
        }
        Scheduler.Changed += Fill;
        window.Closed += (_, _) => { Scheduler.Changed -= Fill; _list = null; };
        Fill();
        window.Show();
    }

    public void Dispose() { _timer.Stop(); Scheduler.Close(); }
}
