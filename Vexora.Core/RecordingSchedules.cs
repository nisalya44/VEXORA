namespace Vexora.Core;

public enum ScheduleStatus { Scheduled, Recording, Completed, Failed, Missed, Cancelled }

/// <summary>No stream URL is stored; the channel is resolved when the recording is due.</summary>
public sealed record ScheduledRecording(string Id, string SourceId, string XmlTvId, string ChannelId, string Title, string ChannelTitle,
    DateTime StartUtc, DateTime StopUtc, ScheduleStatus Status, string Note = "")
{
    public bool Pending => Status is ScheduleStatus.Scheduled or ScheduleStatus.Recording;
    public bool Overlaps(ScheduledRecording o) => StartUtc < o.StopUtc && o.StartUtc < StopUtc;
}

public interface IRecorder
{
    bool Busy { get; }
    int Session { get; }                 // increases with every recording started
    RecordingState State { get; }
    string Status { get; }
    bool TryStart(string url, string title);
    Task StopAsync();
}

/// <summary>Finds the stream for a due recording in the current catalogue.</summary>
public static class RecordingChannels
{
    /// <summary>The scheduled channel first; if it is gone, a channel now mapped to the same guide channel. Null = unavailable.</summary>
    public static string? Resolve(ScheduledRecording r, IEnumerable<IptvChannel> channels, IEnumerable<(IptvChannel Channel, EpgKey? Key)> mapped)
    {
        static bool Usable(IptvChannel c) => !c.Missing && MediaSource.IsNetwork(c.Url);
        return channels.FirstOrDefault(c => c.Id == r.ChannelId && Usable(c))?.Url
            ?? mapped.FirstOrDefault(m => Usable(m.Channel) && m.Key is { } k && k.SourceId == r.SourceId
                && string.Equals(k.XmlTvId, r.XmlTvId, StringComparison.OrdinalIgnoreCase)).Channel?.Url;
    }
}

public sealed class RecordingScheduler
{
    private const int History = 100;
    private const string Waiting = "Conflict: another recording is running. Waiting for it to finish.";
    private bool _closed;
    private readonly IRecorder _recorder;
    private readonly Func<ScheduledRecording, Task<string?>> _resolve;
    private readonly Action<IReadOnlyList<ScheduledRecording>> _save;
    private readonly List<ScheduledRecording> _items;
    private string? _active;
    private int _session;
    private bool _ticking;
    public event Action? Changed;
    public IReadOnlyList<ScheduledRecording> Items => _items;

    public RecordingScheduler(IRecorder recorder, Func<ScheduledRecording, Task<string?>> resolve,
        IEnumerable<ScheduledRecording> saved, Action<IReadOnlyList<ScheduledRecording>> save)
    {
        _recorder = recorder; _resolve = resolve; _save = save;
        _items = saved.Select(i => i.Status == ScheduleStatus.Recording
            ? i with { Status = ScheduleStatus.Failed, Note = "Interrupted: VEXORA closed while recording." } : i).ToList();
    }

    public ScheduledRecording? Find(string sourceId, string xmlTvId, DateTime startUtc) =>
        _items.FirstOrDefault(i => i.Pending && i.SourceId == sourceId && string.Equals(i.XmlTvId, xmlTvId, StringComparison.OrdinalIgnoreCase) && i.StartUtc == startUtc);

    public List<ScheduledRecording> ConflictsWith(ScheduledRecording item) =>
        _items.Where(i => i.Pending && i.Id != item.Id && i.Overlaps(item)).ToList();

    public (ScheduledRecording? Item, string Error) Add(ProgrammeRef p, DateTime now)
    {
        if (p.IptvChannelId == null) return (null, "This programme has no IPTV channel.");
        if (p.StopUtc is not { } stop || stop <= p.StartUtc) return (null, "The guide has no valid end time for this programme.");
        if (stop <= now) return (null, "This programme has already ended.");
        if (Find(p.SourceId, p.XmlTvId, p.StartUtc) != null) return (null, "This programme is already scheduled.");
        var item = new ScheduledRecording(Guid.NewGuid().ToString("N"), p.SourceId, p.XmlTvId, p.IptvChannelId, p.Title, p.ChannelTitle,
            p.StartUtc, stop, ScheduleStatus.Scheduled);
        _items.Add(item);
        Commit();
        return (item, "");
    }

    public async Task CancelAsync(string id)
    {
        var item = _items.FirstOrDefault(i => i.Id == id);
        if (item is not { Pending: true }) return;
        bool stop = _active == id && _recorder.Session == _session;
        if (_active == id) _active = null;
        Update(item with { Status = ScheduleStatus.Cancelled, Note = "" });
        if (stop) await _recorder.StopAsync();
    }

    public async Task TickAsync(DateTime now)
    {
        if (_ticking || _closed) return;
        _ticking = true;
        try
        {
            await SettleActiveAsync(now);
            foreach (var i in _items.Where(i => i.Status == ScheduleStatus.Scheduled && i.StopUtc <= now).ToList())
                Update(i with { Status = ScheduleStatus.Missed });
            if (_active != null) return;
            var due = _items.Where(i => i.Status == ScheduleStatus.Scheduled && i.StartUtc <= now).OrderBy(i => i.StartUtc).FirstOrDefault();
            if (due == null) return;
            if (_recorder.Busy)
            {
                if (due.Note != Waiting) Update(due with { Note = Waiting });
                return;
            }
            var url = await _resolve(due);
            // the user may have cancelled, or started a manual recording, while the channel was being looked up
            if (_closed || !_items.Contains(due) || _recorder.Busy) return;
            if (url == null) Update(due with { Status = ScheduleStatus.Failed, Note = "Channel is no longer available." });
            else if (TryStart(url, due))
            {
                _active = due.Id; _session = _recorder.Session;
                Update(due with { Status = ScheduleStatus.Recording, Note = "" });
            }
            else Update(due with { Status = ScheduleStatus.Failed, Note = _recorder.Status });
        }
        finally { _ticking = false; }
    }

    /// <summary>Stops the scheduled recording at its end time, or notes that it ended by itself.</summary>
    private async Task SettleActiveAsync(DateTime now)
    {
        if (_items.FirstOrDefault(i => i.Id == _active) is not { } a) return;
        bool mine = _recorder.Session == _session;
        if (mine && _recorder.Busy)
        {
            if (now < a.StopUtc || _recorder.State != RecordingState.Recording) return;   // still running or finalizing
            await _recorder.StopAsync();
            if (_active != a.Id) return;                                                  // cancelled while finalizing
        }
        _active = null;
        bool ok = mine && _recorder.State == RecordingState.Completed && now >= a.StopUtc;   // an empty file ends as Failed
        Update(a with { Status = ok ? ScheduleStatus.Completed : ScheduleStatus.Failed,
            Note = ok ? "" : mine ? "Ended early or incomplete. " + _recorder.Status : "Recording was stopped early." });
    }

    private bool TryStart(string url, ScheduledRecording due)
    {
        // an engine error must fail this one schedule, not crash the timer; its message could contain the URL, so it is not kept
        try { return _recorder.TryStart(url, $"{due.ChannelTitle} - {due.Title}"); }
        catch (Exception) { return false; }
    }

    /// <summary>Application shutdown.</summary>
    public void Close()
    {
        _closed = true;
        if (_items.FirstOrDefault(i => i.Id == _active) is { } a)
            Update(a with { Status = ScheduleStatus.Failed, Note = "Interrupted: VEXORA was closed." });
        _active = null;
    }

    private void Update(ScheduledRecording item) { _items[_items.FindIndex(i => i.Id == item.Id)] = item; Commit(); }
    private void Commit()
    {
        foreach (var old in _items.Where(i => !i.Pending).OrderByDescending(i => i.StartUtc).Skip(History).ToList()) _items.Remove(old);
        _save(_items); Changed?.Invoke();
    }
}
