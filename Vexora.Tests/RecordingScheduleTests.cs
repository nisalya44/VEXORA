using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class RecordingScheduleTests
{
    private static readonly DateTime T = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private sealed class Fake : IRecorder
    {
        public bool Busy { get; set; }
        public int Session { get; private set; }
        public RecordingState Ended = RecordingState.Completed;
        public bool Throws;
        public RecordingState State => Busy ? RecordingState.Recording : Ended;
        public string Status => "fake";
        public bool TryStart(string url, string title) { if (Throws) throw new InvalidOperationException(); Session++; return Busy = true; }
        public Task StopAsync() { Busy = false; return Task.CompletedTask; }
    }
    private static ProgrammeRef P(string id, int from, int to) => new("s", id, "c", id, null, null, T.AddMinutes(from), T.AddMinutes(to), "Ch");
    private static RecordingScheduler Make(Fake f, string? url = "http://x/y", IEnumerable<ScheduledRecording>? saved = null) =>
        new(f, _ => Task.FromResult(url), saved ?? [], _ => { });

    [Fact] public void Validates_duplicates_and_conflicts()
    {
        var s = Make(new Fake());
        Assert.Null(s.Add(P("old", -60, -1), T).Item);
        Assert.Null(s.Add(P("bad", 10, 10), T).Item);
        Assert.Null(s.Add(P("open", 10, 20) with { StopUtc = null }, T).Item);
        var a = s.Add(P("a", 10, 20), T).Item!;
        Assert.Null(s.Add(P("a", 10, 20), T).Item);
        s.Add(P("next", 20, 30), T);
        Assert.Empty(s.ConflictsWith(a));
        var b = s.Add(P("b", 15, 25), T).Item!;
        Assert.Single(s.ConflictsWith(a));
        s.CancelAsync(b.Id).Wait();
        Assert.Empty(s.ConflictsWith(a));
    }

    [Fact] public async Task Starts_stops_and_waits_for_busy_recorder()
    {
        var f = new Fake { Busy = true };
        var s = Make(f);
        s.Add(P("a", -5, 30), T);
        await s.TickAsync(T);
        Assert.Equal(ScheduleStatus.Scheduled, s.Items[0].Status);
        Assert.StartsWith("Conflict", s.Items[0].Note);
        f.Busy = false;
        await s.TickAsync(T);
        Assert.Equal(ScheduleStatus.Recording, s.Items[0].Status);
        await s.TickAsync(T.AddMinutes(30));
        Assert.Equal(ScheduleStatus.Completed, s.Items[0].Status);
        Assert.False(f.Busy);
    }

    [Fact] public async Task Missed_and_unavailable()
    {
        var s = Make(new Fake(), null);
        s.Add(P("gone", 0, 10), T);
        await s.TickAsync(T);
        Assert.Equal(ScheduleStatus.Failed, s.Items[0].Status);
        s.Add(P("late", 1, 2), T);
        await s.TickAsync(T.AddHours(1));
        Assert.Equal(ScheduleStatus.Missed, s.Items[1].Status);
    }

    [Fact] public void Persists_across_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new RecordingScheduleStore(dir);
        var s = new RecordingScheduler(new Fake(), _ => Task.FromResult<string?>(null), [], store.Save);
        s.Add(P("a", 10, 20), T);
        Assert.Equal(s.Items[0], Assert.Single(store.Load()));
        Directory.Delete(dir, true);
    }

    [Fact] public async Task Empty_file_manual_stop_and_engine_error_are_failures()
    {
        var f = new Fake();
        var s = Make(f);
        s.Add(P("empty", 0, 10), T);
        await s.TickAsync(T);
        f.Ended = RecordingState.Failed;
        await s.TickAsync(T.AddMinutes(10));
        Assert.Equal(ScheduleStatus.Failed, s.Items[0].Status);
        f.Ended = RecordingState.Completed;
        s.Add(P("stopped", 20, 30), T);
        await s.TickAsync(T.AddMinutes(20));
        f.Busy = false;
        await s.TickAsync(T.AddMinutes(21));
        Assert.Equal(ScheduleStatus.Failed, s.Items[1].Status);
        f.Throws = true;
        s.Add(P("boom", 40, 50), T);
        await s.TickAsync(T.AddMinutes(40));
        Assert.Equal(ScheduleStatus.Failed, s.Items[2].Status);
    }

    [Fact] public async Task Back_to_back_hands_over_and_cancel_stops()
    {
        var f = new Fake();
        var s = Make(f);
        s.Add(P("a", 0, 10), T);
        var b = s.Add(P("b", 10, 20), T).Item!;
        await s.TickAsync(T);
        await s.TickAsync(T.AddMinutes(10));
        Assert.Equal(ScheduleStatus.Completed, s.Items[0].Status);
        Assert.Equal(ScheduleStatus.Recording, s.Items[1].Status);
        await s.CancelAsync(b.Id);
        Assert.False(f.Busy);
        Assert.Equal(ScheduleStatus.Cancelled, s.Items[1].Status);
    }

    [Fact] public void Resolves_only_available_channels()
    {
        var r = new ScheduledRecording("1", "s", "news", "old", "t", "c", T, T.AddHours(1), ScheduleStatus.Scheduled);
        var gone = new IptvChannel { Id = "old", Url = "http://h/old", Missing = true };
        var next = new IptvChannel { Id = "new", Url = "http://h/new" };
        Assert.Null(RecordingChannels.Resolve(r, [gone], []));
        Assert.Null(RecordingChannels.Resolve(r, [new IptvChannel { Id = "old", Url = "bad" }], []));
        Assert.Equal("http://h/new", RecordingChannels.Resolve(r, [gone, next], [(next, new EpgKey("s", "NEWS"))]));
    }

    [Fact] public void Damaged_file_falls_back_to_backup()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var store = new RecordingScheduleStore(dir);
        var r = new ScheduledRecording("1", "s", "x", "c", "t", "c", T, T.AddHours(1), ScheduleStatus.Scheduled);
        store.Save([r]); store.Save([r]);
        File.WriteAllText(Path.Combine(dir, "recording-schedules.json"), "{broken");
        Assert.Equal(r, Assert.Single(store.Load()));
        Directory.Delete(dir, true);
    }

    [Fact] public void Interrupted_recording_is_failed_after_restart()
    {
        var r = new ScheduledRecording("1", "s", "x", "c", "t", "c", T, T.AddHours(1), ScheduleStatus.Recording);
        Assert.Equal(ScheduleStatus.Failed, Make(new Fake(), saved: [r]).Items[0].Status);
    }
}
