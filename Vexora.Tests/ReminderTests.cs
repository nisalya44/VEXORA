using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ReminderTests
{
    private static readonly DateTime T = new(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
    private static ProgrammeRef Ref(string title = "News", DateTime? start = null, string channel = "a", bool open = false) =>
        new("s", channel, "iptv1", title, null, null, start ?? T, open ? null : (start ?? T).AddHours(1), "Alpha TV");

    private static List<(string, EpgData)> Guide(params (string Title, DateTime Start)[] shows) => new()
    {
        ("s", new EpgData(new(), shows.Select(x => new EpgProgramme { ChannelId = "a", StartUtc = x.Start, StopUtc = x.Start.AddHours(1),
            Titles = new() { new(null, x.Title) } }).ToList(), new(), 0))
    };

    private static (ProgrammeBook, ProgrammeReminder) One(int lead = 10)
    {
        var b = new ProgrammeBook();
        return (b, b.AddReminder(Ref(), lead, T.AddHours(-2)));
    }

    [Theory]
    [InlineData(0)] [InlineData(5)] [InlineData(10)] [InlineData(15)] [InlineData(30)]
    public void Fires_once_at_the_lead_time(int lead)
    {
        var (b, r) = One(lead);
        Assert.Equal(T.AddMinutes(-lead), r.TriggerUtc);
        Assert.Empty(b.TakeDue(r.TriggerUtc.AddSeconds(-1), 10));
        Assert.Equal(NoticeKind.Due, Assert.Single(b.TakeDue(r.TriggerUtc, 10)).Kind);
        Assert.Empty(b.TakeDue(r.TriggerUtc.AddMinutes(1), 10));
    }

    [Fact]
    public void Validation_duplicates_and_unknown_stop()
    {
        var (b, _) = One();
        Assert.Throws<InvalidOperationException>(() => b.AddReminder(Ref(), 10, T.AddHours(-1)));
        Assert.Throws<InvalidOperationException>(() => b.AddReminder(Ref(start: default(DateTime)), 0, T.AddHours(-1)));
        Assert.Throws<InvalidOperationException>(() => b.AddReminder(Ref(), 0, T));
        Assert.Throws<InvalidOperationException>(() => b.AddReminder(Ref(), 1441, T.AddHours(-1)));
        b.AddReminder(Ref(channel: "b", open: true), 0, T.AddHours(-1));
        Assert.Equal(2, b.TakeDue(T, 10).Count);                       // simultaneous
        b.AddWatch(Ref(), T); b.AddWatch(Ref(), T); b.AddWatch(Ref(channel: "b"), T);
        Assert.Equal(2, b.Watchlist.Count);                            // same title, different channels
    }

    [Fact]
    public void Missed_cancelled_and_disabled()
    {
        var (b, r) = One();
        Assert.Equal(NoticeKind.Due, Assert.Single(b.TakeDue(r.TriggerUtc.AddMinutes(10), 10)).Kind);
        (b, r) = One();
        Assert.Equal(NoticeKind.Missed, Assert.Single(b.TakeDue(r.TriggerUtc.AddMinutes(11), 10)).Kind);
        Assert.Equal(ReminderStatus.Missed, r.Status);
        (b, r) = One();
        b.Cancel(r.Id);
        Assert.Empty(b.TakeDue(T, 10));
        (b, r) = One();
        b.Disable(r.Id);
        Assert.Empty(b.TakeDue(T, 10));
        b.Enable(r.Id, T.AddHours(-1));
        Assert.Single(b.TakeDue(T.AddMinutes(-10), 10));
    }

    [Fact]
    public void Snooze_moves_the_trigger_and_is_limited()
    {
        var (b, r) = One();
        Assert.Throws<InvalidOperationException>(() => b.Snooze(r.Id, 5, T.AddHours(-1)));
        var now = r.TriggerUtc;
        b.TakeDue(now, 10);
        for (int i = 0; i < ProgrammeBook.MaxSnoozes; i++)
        {
            b.Snooze(r.Id, 5, now);
            Assert.Empty(b.TakeDue(now.AddMinutes(4), 10));
            now = now.AddMinutes(5);
            Assert.Single(b.TakeDue(now, 10));
        }
        Assert.Throws<InvalidOperationException>(() => b.Snooze(r.Id, 5, now));
        Assert.Throws<InvalidOperationException>(() => b.Snooze(r.Id, 5, T.AddHours(2)));
    }

    [Fact]
    public void Moved_programme_is_not_sent_as_normal_and_can_be_accepted()
    {
        var (b, r) = One();
        b.AddWatch(Ref(), T.AddHours(-2));
        Assert.True(b.Reconcile(Guide(("News", T.AddHours(2))), new[] { "s" }, T.AddHours(-1)));
        Assert.Equal((ScheduleChange.Changed, (DateTime?)T.AddHours(2)), (r.Change, r.NewStartUtc));
        Assert.Equal(NoticeKind.ScheduleChanged, Assert.Single(b.TakeDue(T.AddMinutes(-10), 10)).Kind);
        b.AcceptChange(r.Id, T.AddMinutes(-5));
        Assert.Equal((ReminderStatus.Scheduled, T.AddMinutes(110)), (r.Status, r.TriggerUtc));
        Assert.Single(b.Reminders);
        Assert.Equal(T.AddHours(2), b.Watchlist[0].StartUtc);
    }

    [Fact]
    public void Keeping_the_original_time_delivers_normally()
    {
        var (b, r) = One();
        b.Reconcile(Guide(("News", T.AddHours(2))), new[] { "s" }, T.AddHours(-1));
        b.KeepOriginal(r.Id, T.AddHours(-1));
        b.Reconcile(Guide(("News", T.AddHours(2))), new[] { "s" }, T.AddHours(-1));
        Assert.Equal(NoticeKind.Due, Assert.Single(b.TakeDue(T.AddMinutes(-10), 10)).Kind);
    }

    [Fact]
    public void Title_change_removal_and_missing_guides()
    {
        var (b, r) = One();
        var before = T.AddHours(-1);
        Assert.False(b.Reconcile(Guide(("News", T)), new[] { "s" }, before));
        b.Reconcile(Guide(("Special", T)), new[] { "s" }, before);
        Assert.Equal((ScheduleChange.Changed, "Special"), (r.Change, r.NewTitle));
        b.Reconcile(Guide(("Other", T.AddHours(3))), new[] { "s" }, before);
        Assert.Equal(ScheduleChange.Unavailable, r.Change);
        b.Reconcile(Guide(("News", T)), new[] { "s" }, before);
        Assert.Equal(ScheduleChange.None, r.Change);
        Assert.False(b.Reconcile(new List<(string, EpgData)>(), new[] { "s" }, before));       // disabled or unreadable
        Assert.False(b.Reconcile(Guide(("Early", T.AddHours(-3))), new[] { "s" }, before));   // guide ends before it
        b.Reconcile(new List<(string, EpgData)>(), Array.Empty<string>(), before);            // source removed
        Assert.Equal(ScheduleChange.Unavailable, r.Change);
    }

    [Fact]
    public void Two_possible_new_times_are_not_guessed()
    {
        var (b, r) = One();
        b.Reconcile(Guide(("News", T.AddHours(1)), ("News", T.AddHours(2))), new[] { "s" }, T.AddHours(-1));
        Assert.Equal(ScheduleChange.Unavailable, r.Change);
    }

    [Fact]
    public void Zones_only_affect_display()
    {
        var plus = TimeZoneInfo.CreateCustomTimeZone("p", new TimeSpan(5, 30, 0), "p", "p");
        var minus = TimeZoneInfo.CreateCustomTimeZone("m", TimeSpan.FromHours(-5), "m", "m");
        Assert.Contains("23:30 (UTC+05:30)", ReminderText.At(T, plus));
        Assert.Contains("13:00 (UTC-05:00)", ReminderText.At(T, minus));
        Assert.Contains("18:00 (UTC+00:00)", ReminderText.At(T, TimeZoneInfo.Utc));
        Assert.Equal(TimeZoneInfo.Local, ReminderText.Zone(""));
        var london = ReminderText.Zone("Europe/London");
        var fold = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);
        Assert.NotEqual(ReminderText.At(fold, london), ReminderText.At(fold.AddHours(1), london));
    }

    [Fact]
    public async Task Survives_restart_without_delivering_twice()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var store = new ReminderStore(dir);
        await store.UpdateAsync(b => { b.AddWatch(Ref(), T); b.AddReminder(Ref(), 10, T.AddHours(-1)); });
        var restarted = new ReminderStore(dir);
        var sent = await restarted.UpdateAsync(b => { var n = b.TakeDue(T.AddMinutes(-10), 10); return (n, n.Count > 0); });
        Assert.Single(sent);
        var book = await new ReminderStore(dir).SnapshotAsync();
        Assert.Single(book.Watchlist);
        Assert.Equal(ReminderStatus.Delivered, book.Reminders[0].Status);
        Assert.Empty(book.TakeDue(T, 10));
        await new ReminderStore(dir).UpdateAsync(b => b.Snooze(b.Reminders[0].Id, 5, T));
        Assert.Equal(ReminderStatus.Snoozed, (await new ReminderStore(dir).SnapshotAsync()).Reminders[0].Status);
    }

    [Fact]
    public async Task Recovers_from_damage_and_keeps_concurrent_changes()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var store = new ReminderStore(dir);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => store.UpdateAsync(b => { b.AddWatch(Ref(channel: "c" + i), T); }))));
        Assert.Equal(20, (await new ReminderStore(dir).SnapshotAsync()).Watchlist.Count);
        var file = Path.Combine(dir, "epg", "reminders.json");
        File.WriteAllText(file, "{ broken");
        Assert.Equal(19, (await new ReminderStore(dir).SnapshotAsync()).Watchlist.Count);      // the backup
        File.WriteAllText(file, "{\"Watchlist\":[5,{\"StartUtc\":\"no\"},{}],\"Reminders\":null}");
        Assert.Empty((await new ReminderStore(dir).SnapshotAsync()).Watchlist);
    }
}
