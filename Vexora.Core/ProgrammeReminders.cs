namespace Vexora.Core;

public enum ReminderStatus { Scheduled, Snoozed, Delivered, Acknowledged, Cancelled, Missed, Invalidated, Disabled }
public enum WatchStatus { WantToWatch, Watched, NotInterested }
public enum ScheduleChange { None, Changed, Unavailable }
public enum ProgrammeState { Upcoming, StartingSoon, Airing, Finished, ScheduleChanged, Unavailable }

/// <summary>A guide programme on a particular channel, as picked by the user.</summary>
public sealed record ProgrammeRef(string SourceId, string XmlTvId, string? IptvChannelId, string Title, string? Subtitle,
    string? Episode, DateTime StartUtc, DateTime? StopUtc, string ChannelTitle);

/// <summary>What watchlist entries and reminders share. Identity is source + guide channel + start, never the title alone.</summary>
public abstract class ScheduledItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceId { get; set; } = "";
    public string XmlTvId { get; set; } = "";
    public string? IptvChannelId { get; set; }
    public string ProgrammeTitle { get; set; } = "";
    public string? ProgrammeSubtitle { get; set; }
    public string? Episode { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime? StopUtc { get; set; }                  // null = unknown, never invented
    public string ChannelTitle { get; set; } = "";
    public ScheduleChange Change { get; set; }
    public DateTime? NewStartUtc { get; set; }
    public DateTime? NewStopUtc { get; set; }
    public string? NewTitle { get; set; }

    public bool Matches(string sourceId, string xmlTvId, DateTime startUtc) =>
        SourceId == sourceId && string.Equals(XmlTvId, xmlTvId, StringComparison.OrdinalIgnoreCase)
        && (StartUtc == startUtc || (Change == ScheduleChange.Changed && NewStartUtc == startUtc));

    /// <summary>A programme with no stop time is treated as over three hours after it starts.</summary>
    public bool HasEnded(DateTime now) => now >= (StopUtc ?? StartUtc.AddHours(3));

    internal void Set(ProgrammeRef p)
    {
        (SourceId, XmlTvId, IptvChannelId, ProgrammeTitle, ProgrammeSubtitle, Episode, StartUtc, StopUtc, ChannelTitle) =
            (p.SourceId, p.XmlTvId, p.IptvChannelId, p.Title, p.Subtitle, p.Episode, p.StartUtc, p.StopUtc, p.ChannelTitle);
    }
}

public sealed class WatchlistEntry : ScheduledItem
{
    public DateTime AddedUtc { get; set; }
    public string Note { get; set; } = "";
    public WatchStatus Watch { get; set; }

    public ProgrammeState State(DateTime now)
    {
        if (Change == ScheduleChange.Unavailable && !HasEnded(now)) return ProgrammeState.Unavailable;
        if (Change == ScheduleChange.Changed && !HasEnded(now)) return ProgrammeState.ScheduleChanged;
        if (HasEnded(now)) return ProgrammeState.Finished;
        if (now >= StartUtc) return ProgrammeState.Airing;
        return StartUtc - now <= TimeSpan.FromMinutes(30) ? ProgrammeState.StartingSoon : ProgrammeState.Upcoming;
    }
}

public sealed class ProgrammeReminder : ScheduledItem
{
    public string? WatchlistEntryId { get; set; }
    public int LeadMinutes { get; set; }
    public DateTime TriggerUtc { get; set; }
    public ReminderStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? DeliveredUtc { get; set; }
    public DateTime? SnoozedUntilUtc { get; set; }
    public DateTime? LastNotificationUtc { get; set; }
    public DateTime? UserAcknowledgedUtc { get; set; }
    public int SnoozeCount { get; set; }
    public bool KeepOriginal { get; set; }                  // the user chose to keep the old time after a guide change

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsActive => Status is ReminderStatus.Scheduled or ReminderStatus.Snoozed or ReminderStatus.Disabled;

    /// <summary>When this reminder should next be looked at. A programme moved earlier is warned about early.</summary>
    public DateTime DueUtc()
    {
        if (Status == ReminderStatus.Snoozed && SnoozedUntilUtc is { } s) return s;
        if (Change == ScheduleChange.Changed && !KeepOriginal && NewStartUtc is { } n && n.AddMinutes(-LeadMinutes) < TriggerUtc)
            return n.AddMinutes(-LeadMinutes);
        return TriggerUtc;
    }
}
