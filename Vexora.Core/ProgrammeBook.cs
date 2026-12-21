namespace Vexora.Core;

/// <summary>
/// The watchlist and reminders, and every rule about them. No clock, files or UI: the caller passes "now" in UTC.
/// Rule violations throw <see cref="InvalidOperationException"/> with a message that can be shown to the user.
/// </summary>
public sealed class ProgrammeBook
{
    public const int MaxWatch = 1000, MaxReminders = 2000, MaxLeadMinutes = 1440, MaxSnoozes = 5, MaxNote = 500;
    private static readonly TimeSpan MoveWindow = TimeSpan.FromHours(12);

    public List<WatchlistEntry> Watchlist { get; set; } = new();
    public List<ProgrammeReminder> Reminders { get; set; } = new();

    public WatchlistEntry? FindWatch(string source, string channel, DateTime start) => Watchlist.FirstOrDefault(w => w.Matches(source, channel, start));
    public IEnumerable<ProgrammeReminder> FindReminders(string source, string channel, DateTime start) => Reminders.Where(r => r.Matches(source, channel, start));

    private static void Require(ProgrammeRef p)
    {
        if (p.StartUtc == default || string.IsNullOrWhiteSpace(p.SourceId) || string.IsNullOrWhiteSpace(p.XmlTvId) || string.IsNullOrWhiteSpace(p.Title))
            throw new InvalidOperationException("This programme record is incomplete.");
    }

    // ---------------------------------------------------------------- watchlist
    public WatchlistEntry AddWatch(ProgrammeRef p, DateTime now)
    {
        Require(p);
        if (FindWatch(p.SourceId, p.XmlTvId, p.StartUtc) is { } existing) return existing;
        if (Watchlist.Count >= MaxWatch) throw new InvalidOperationException("The watchlist is full. Remove some programmes first.");
        var w = new WatchlistEntry { AddedUtc = now };
        w.Set(p);
        Watchlist.Add(w);
        foreach (var r in FindReminders(p.SourceId, p.XmlTvId, p.StartUtc)) r.WatchlistEntryId = w.Id;
        return w;
    }

    /// <summary>Reminders are independent: removing an entry does not cancel them.</summary>
    public bool RemoveWatch(string id)
    {
        foreach (var r in Reminders.Where(r => r.WatchlistEntryId == id)) r.WatchlistEntryId = null;
        return Watchlist.RemoveAll(w => w.Id == id) > 0;
    }

    public int ClearFinished(DateTime now)
    {
        var ids = Watchlist.Where(w => w.HasEnded(now)).Select(w => w.Id).ToList();
        foreach (var id in ids) RemoveWatch(id);
        return ids.Count;
    }

    // ---------------------------------------------------------------- reminders
    private static void CheckLead(int lead)
    {
        if (lead < 0 || lead > MaxLeadMinutes) throw new InvalidOperationException($"Choose a lead time from 0 to {MaxLeadMinutes} minutes.");
    }

    private bool HasDuplicate(ScheduledItem p, int lead, string? exceptId) =>
        Reminders.Any(r => r.Id != exceptId && r.IsActive && r.LeadMinutes == lead && r.Matches(p.SourceId, p.XmlTvId, p.StartUtc));

    public ProgrammeReminder AddReminder(ProgrammeRef p, int lead, DateTime now, int maxActive = 200)
    {
        Require(p);
        CheckLead(lead);
        if (p.StartUtc <= now) throw new InvalidOperationException("This programme has already started.");
        var r = new ProgrammeReminder { CreatedUtc = now, LeadMinutes = lead, TriggerUtc = p.StartUtc.AddMinutes(-lead) };
        r.Set(p);
        if (HasDuplicate(r, lead, null)) throw new InvalidOperationException("You already have that reminder.");
        if (Reminders.Count(x => x.IsActive) >= maxActive || Reminders.Count >= MaxReminders)
            throw new InvalidOperationException("Too many reminders. Cancel or clear some first.");
        r.WatchlistEntryId = FindWatch(p.SourceId, p.XmlTvId, p.StartUtc)?.Id;
        Reminders.Add(r);
        return r;
    }

    private ProgrammeReminder Get(string id) => Reminders.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("That reminder no longer exists.");

    private void Schedule(ProgrammeReminder r, int lead, DateTime now)
    {
        CheckLead(lead);
        if (r.StartUtc <= now) throw new InvalidOperationException("This programme has already started.");
        if (HasDuplicate(r, lead, r.Id)) throw new InvalidOperationException("You already have that reminder.");
        (r.LeadMinutes, r.TriggerUtc, r.Status, r.SnoozedUntilUtc, r.SnoozeCount, r.DeliveredUtc, r.UserAcknowledgedUtc) =
            (lead, r.StartUtc.AddMinutes(-lead), ReminderStatus.Scheduled, null, 0, null, null);
    }

    public void Edit(string id, int lead, DateTime now) => Schedule(Get(id), lead, now);
    public void Enable(string id, DateTime now) { var r = Get(id); Schedule(r, r.LeadMinutes, now); }
    public void Disable(string id) { var r = Get(id); if (r.IsActive) r.Status = ReminderStatus.Disabled; }
    public void Cancel(string id) => Get(id).Status = ReminderStatus.Cancelled;
    public void Acknowledge(string id, DateTime now) { var r = Get(id); (r.Status, r.UserAcknowledgedUtc) = (ReminderStatus.Acknowledged, now); }

    public void Snooze(string id, int minutes, DateTime now)
    {
        var r = Get(id);
        if (r.Status is ReminderStatus.Scheduled or ReminderStatus.Cancelled or ReminderStatus.Disabled)
            throw new InvalidOperationException("Only a reminder that has already alerted can be snoozed.");
        if (r.HasEnded(now)) throw new InvalidOperationException("This programme has already ended, so it cannot be snoozed.");
        if (r.SnoozeCount >= MaxSnoozes) throw new InvalidOperationException($"A reminder can be snoozed {MaxSnoozes} times at most.");
        (r.Status, r.SnoozedUntilUtc) = (ReminderStatus.Snoozed, now.AddMinutes(Math.Clamp(minutes, 1, 60)));
        r.SnoozeCount++;
    }

    public int ClearOld() => Reminders.RemoveAll(r => r.Status is ReminderStatus.Delivered or ReminderStatus.Acknowledged
        or ReminderStatus.Missed or ReminderStatus.Cancelled or ReminderStatus.Invalidated);

    public bool Purge(DateTime now, int retentionDays) => retentionDays > 0 && Reminders.RemoveAll(r =>
        r.Status is not (ReminderStatus.Scheduled or ReminderStatus.Snoozed)
        && now - (r.DeliveredUtc ?? r.UserAcknowledgedUtc ?? r.StartUtc) > TimeSpan.FromDays(retentionDays)
        && r.HasEnded(now)) > 0;

    // ---------------------------------------------------------------- delivery
    /// <summary>
    /// Marks everything that is due and returns it. The new status is what stops a second delivery, so save before showing.
    /// Anything later than the grace period (or already over) is reported as missed instead of as a fresh alert.
    /// </summary>
    public List<ReminderNotice> TakeDue(DateTime now, int graceMinutes)
    {
        var notices = new List<ReminderNotice>();
        foreach (var r in Reminders.Where(r => r.Status is ReminderStatus.Scheduled or ReminderStatus.Snoozed).OrderBy(r => r.StartUtc).ToList())
        {
            var due = r.DueUtc();
            if (now < due) continue;
            bool changed = r.Change != ScheduleChange.None && !r.KeepOriginal;
            NoticeKind kind;
            // A changed programme is judged by its new end, so a delayed show is not written off as over.
            var end = changed && r.NewStartUtc is { } n ? r.NewStopUtc ?? n.AddHours(3) : r.StopUtc ?? r.StartUtc.AddHours(3);
            if (now - due > TimeSpan.FromMinutes(graceMinutes) || now >= end) (r.Status, kind) = (ReminderStatus.Missed, NoticeKind.Missed);
            else if (changed)
                (r.Status, kind) = (ReminderStatus.Invalidated, r.Change == ScheduleChange.Changed ? NoticeKind.ScheduleChanged : NoticeKind.Unavailable);
            else (r.Status, r.DeliveredUtc, kind) = (ReminderStatus.Delivered, now, NoticeKind.Due);
            r.SnoozedUntilUtc = null;
            r.LastNotificationUtc = now;
            notices.Add(new(kind, r));
        }
        return notices;
    }

    // ---------------------------------------------------------------- guide changes
    private sealed record Outcome(ScheduleChange Change, DateTime? Start, DateTime? Stop, string? Title);

    /// <summary>
    /// Compares saved programmes with freshly loaded guide data. Only sources present in <paramref name="guides"/> say anything:
    /// a failed refresh keeps the old cache, and a disabled or unreadable source leaves its items untouched.
    /// </summary>
    /// <param name="allSources">Ids of every configured source. Items of a removed source become unavailable.</param>
    public bool Reconcile(IReadOnlyList<(string SourceId, EpgData Data)> guides, IReadOnlyCollection<string> allSources, DateTime now)
    {
        bool dirty = false;
        var items = Watchlist.Cast<ScheduledItem>()
            .Concat(Reminders.Where(r => r.IsActive || r.Status == ReminderStatus.Invalidated))
            .Where(i => i.StartUtc > now || i.NewStartUtc > now).ToList();
        var lists = new Dictionary<EpgKey, List<EpgProgramme>>();
        foreach (var item in items)
        {
            var guide = guides.FirstOrDefault(g => g.SourceId == item.SourceId);
            Outcome? o;
            if (guide.Data == null) o = allSources.Contains(item.SourceId) ? null : new(ScheduleChange.Unavailable, null, null, null);
            else
            {
                var key = new EpgKey(item.SourceId, item.XmlTvId.ToUpperInvariant());
                if (!lists.TryGetValue(key, out var list))
                    lists[key] = list = guide.Data.Programmes.Where(p => string.Equals(p.ChannelId, item.XmlTvId, StringComparison.OrdinalIgnoreCase)).ToList();
                o = Compare(item, list);
            }
            if (o != null) dirty |= Apply(item, o);
        }
        return dirty;
    }

    private static bool SameTitle(EpgProgramme p, string title) => p.Titles.Any(t => EpgMatcher.Normalize(t.Value) == EpgMatcher.Normalize(title));

    private static Outcome? Compare(ScheduledItem item, List<EpgProgramme> list)
    {
        var slot = list.Where(p => p.StartUtc == item.StartUtc).ToList();
        if (slot.FirstOrDefault(p => SameTitle(p, item.ProgrammeTitle)) is { } same) return new(ScheduleChange.None, null, same.StopUtc, null);

        // Moved: same title (and episode, when known) nearby, and only if that leaves exactly one candidate.
        var moved = list.Where(p => SameTitle(p, item.ProgrammeTitle) && (p.StartUtc - item.StartUtc).Duration() <= MoveWindow
            && (string.IsNullOrEmpty(item.Episode) || p.Episode == item.Episode)
            && (string.IsNullOrEmpty(item.ProgrammeSubtitle) || p.SubTitles.Any(t => t.Value == item.ProgrammeSubtitle))).ToList();
        if (moved.Count == 1) return new(ScheduleChange.Changed, moved[0].StartUtc, moved[0].StopUtc, null);

        if (slot.Count == 1) return new(ScheduleChange.Changed, slot[0].StartUtc, slot[0].StopUtc, slot[0].Titles.FirstOrDefault()?.Value);
        // A guide that ends before this programme says nothing about it.
        if (list.Count > 0 && list.Max(p => p.StartUtc) < item.StartUtc) return null;
        return new(ScheduleChange.Unavailable, null, null, null);
    }

    private static bool Apply(ScheduledItem item, Outcome o)
    {
        var before = (item.Change, item.NewStartUtc, item.NewStopUtc, item.NewTitle, item.StopUtc);
        if (o.Change == ScheduleChange.None)
        {
            item.StopUtc = o.Stop ?? item.StopUtc;
            (item.Change, item.NewStartUtc, item.NewStopUtc, item.NewTitle) = (ScheduleChange.None, null, null, null);
        }
        else (item.Change, item.NewStartUtc, item.NewStopUtc, item.NewTitle) = (o.Change, o.Start, o.Stop, o.Title);
        bool changed = before != (item.Change, item.NewStartUtc, item.NewStopUtc, item.NewTitle, item.StopUtc);

        // A different change is a new decision for the user.
        if (item is ProgrammeReminder r && changed && (before.Change, before.NewStartUtc, before.NewTitle) != (r.Change, r.NewStartUtc, r.NewTitle))
        {
            r.KeepOriginal = false;
            if (r.Change == ScheduleChange.None && r.Status == ReminderStatus.Invalidated && r.TriggerUtc > r.LastNotificationUtc) r.Status = ReminderStatus.Scheduled;
        }
        return changed;
    }

    /// <summary>The user accepted the new schedule. Applies to the watchlist entry and every live reminder of that programme.</summary>
    public void AcceptChange(string itemId, DateTime now)
    {
        var item = Watchlist.Cast<ScheduledItem>().Concat(Reminders).FirstOrDefault(i => i.Id == itemId);
        if (item is not { Change: ScheduleChange.Changed, NewStartUtc: { } start }) throw new InvalidOperationException("There is no new time to apply.");
        var (source, channel, old) = (item.SourceId, item.XmlTvId, item.StartUtc);
        bool Same(ScheduledItem i) => i.SourceId == source && i.XmlTvId == channel && i.StartUtc == old;
        var reminders = Reminders.Where(r => Same(r) && (r.IsActive || r.Status == ReminderStatus.Invalidated || r.Id == itemId)).ToList();
        foreach (var i in Watchlist.Where(Same).Cast<ScheduledItem>().Concat(reminders))
        {
            (i.StartUtc, i.StopUtc, i.ProgrammeTitle) = (start, i.NewStopUtc, i.NewTitle ?? i.ProgrammeTitle);
            (i.Change, i.NewStartUtc, i.NewStopUtc, i.NewTitle) = (ScheduleChange.None, null, null, null);
        }
        var seen = new HashSet<int>();
        foreach (var r in reminders)
        {
            (r.TriggerUtc, r.SnoozedUntilUtc, r.KeepOriginal) = (start.AddMinutes(-r.LeadMinutes), null, false);
            if (r.Status != ReminderStatus.Disabled) r.Status = start > now ? ReminderStatus.Scheduled : ReminderStatus.Missed;
            if (!seen.Add(r.LeadMinutes)) r.Status = ReminderStatus.Cancelled;
        }
    }

    public void KeepOriginal(string reminderId, DateTime now)
    {
        var r = Get(reminderId);
        r.KeepOriginal = true;
        if (r.Status == ReminderStatus.Invalidated) r.Status = r.TriggerUtc > now ? ReminderStatus.Scheduled : ReminderStatus.Acknowledged;
    }

    // ---------------------------------------------------------------- loading
    public ProgrammeBook Sanitize()
    {
        static bool Valid(ScheduledItem i) => !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.SourceId)
            && !string.IsNullOrWhiteSpace(i.XmlTvId) && i.ProgrammeTitle != null && i.ChannelTitle != null && i.StartUtc != default;
        static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);
        static void Fix(ScheduledItem i) { i.StartUtc = Utc(i.StartUtc); if (i.StopUtc is { } s) i.StopUtc = s > i.StartUtc ? Utc(s) : null; }

        Watchlist = (Watchlist ?? new()).Where(w => w != null && Valid(w)).DistinctBy(w => w.Id)
            .DistinctBy(w => (w.SourceId, w.XmlTvId.ToUpperInvariant(), w.StartUtc)).Take(MaxWatch).ToList();
        foreach (var w in Watchlist) { Fix(w); w.Note ??= ""; if (!Enum.IsDefined(w.Watch)) w.Watch = WatchStatus.WantToWatch; }

        Reminders = (Reminders ?? new()).Where(r => r != null && Valid(r) && Enum.IsDefined(r.Status) && r.LeadMinutes is >= 0 and <= MaxLeadMinutes)
            .DistinctBy(r => r.Id).Take(MaxReminders).ToList();
        foreach (var r in Reminders) { Fix(r); r.TriggerUtc = r.TriggerUtc == default ? r.StartUtc.AddMinutes(-r.LeadMinutes) : Utc(r.TriggerUtc); }
        var live = new HashSet<(string, string, DateTime, int)>();
        Reminders.RemoveAll(r => r.IsActive && !live.Add((r.SourceId, r.XmlTvId.ToUpperInvariant(), r.StartUtc, r.LeadMinutes)));
        return this;
    }
}
