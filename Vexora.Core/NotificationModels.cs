namespace Vexora.Core;

public enum NoticeKind { Due, ScheduleChanged, Unavailable, Missed }

/// <summary>One thing to tell the user. The reminder is a snapshot taken at the moment of delivery.</summary>
public sealed record ReminderNotice(NoticeKind Kind, ProgrammeReminder Reminder);

/// <summary>Display-only time formatting. Stored values stay in UTC.</summary>
public static class ReminderText
{
    public static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrEmpty(id) || id == "vexora-local") return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Local; }
    }

    /// <summary>Includes the offset, so a repeated hour at a daylight-saving change stays unambiguous.</summary>
    public static string At(DateTime utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        var offset = zone.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return $"{local:ddd d MMM HH:mm} (UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm})";
    }

    public static string Until(DateTime start, DateTime now)
    {
        var minutes = (int)Math.Ceiling((start - now).TotalMinutes);
        if (minutes > 120) return $"Starts in {minutes / 60} h {minutes % 60} min";
        if (minutes > 0) return $"Starts in {minutes} minute{(minutes == 1 ? "" : "s")}";
        return minutes == 0 ? "Starting now" : $"Started {-minutes} minute{(minutes == -1 ? "" : "s")} ago";
    }

    public static string Lead(int minutes) => minutes == 0 ? "At programme start" : $"{minutes} minutes before";
}
