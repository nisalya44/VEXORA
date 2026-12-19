using System.Globalization;
namespace Vexora.Core;

// ---------------------------------------------------------------------------------------------
// Phase 3C: playback resume intelligence.
// Everything here is plain, deterministic logic (no player, no UI, no disk writes) so it can be unit tested.
// The resume records themselves still live in SessionState.ResumePoints inside the one settings.json file.
// ---------------------------------------------------------------------------------------------

/// <summary>Why a media file is being started. Keeps "open", "next", "restart" and "continue watching" from sharing one policy.</summary>
public enum ResumeIntent
{
    /// <summary>Do not resume and do not touch the saved position (next / previous track, bookmark jumps).</summary>
    None,
    /// <summary>A manual open: the Resume mode preference (Never / Ask / Always) decides.</summary>
    Policy,
    /// <summary>The user explicitly asked to continue (Continue Watching): resumes whatever the Resume mode is.</summary>
    Resume,
    /// <summary>The user explicitly asked to start from the beginning: the saved position is forgotten.</summary>
    StartOver,
}

public enum CheckpointReason { Periodic, Pause, Seek, MediaChange, Closing, Stop, Lifecycle, Ended }

public enum CheckpointOutcome
{
    /// <summary>Nothing was stored (too early, too short, unconfirmed near-end position, ...).</summary>
    Ignored,
    /// <summary>The stored record already describes this position closely enough: no write is needed.</summary>
    Unchanged,
    Saved,
    /// <summary>The media was watched to the completion threshold: it left the Continue Watching list.</summary>
    Completed,
}

public enum CheckpointKind { Ignore, Save, Complete }

public enum FileCheck { Unknown, Unchanged, Changed }

public enum ResumeSkip { None, UnknownDuration, DurationChanged, NearEnd, Invalid }

public enum ResumePromptResult { Resume, StartOver, Cancel }

/// <summary>What the resume dialog shows.</summary>
public sealed record ResumePromptInfo(string Title, string Path, long TimeMs, long DurationMs, double Fraction, DateTime LastPlayed, bool FileChanged);

/// <summary>Cheap file metadata (size and last write time). Never a hash.</summary>
public readonly record struct FileFingerprint(long Size, long ModifiedUtcTicks)
{
    /// <summary>Null when the file does not exist or the metadata cannot be read.</summary>
    public static FileFingerprint? TryRead(string path)
    {
        try
        {
            var f = new FileInfo(path);
            return f.Exists ? new FileFingerprint(f.Length, f.LastWriteTimeUtc.Ticks) : null;
        }
        catch { return null; }
    }
}

public static class ResumeRules
{
    /// <summary>Positions earlier than this are not worth resuming.</summary>
    public const long MinResumeMs = 10_000;
    /// <summary>Media shorter than this never gets a resume position.</summary>
    public const long MinMediaMs = 30_000;
    /// <summary>A checkpoint closer than this to the stored one is not written again.</summary>
    public const long MinChangeMs = 1_500;
    /// <summary>A resume target is never placed in the last half second: LibVLC would report the end immediately.</summary>
    public const long EndGuardMs = 500;
    /// <summary>Playback must run this long after the last seek before a position near the end counts as watched.</summary>
    public const long NaturalProgressMs = 3_000;
    /// <summary>How long a resume waits for the media to become seekable before giving up.</summary>
    public const long ReadyTimeoutMs = 20_000;
    public const long PeriodicCheckpointMs = 15_000;

    public const int DefaultCompletionPercent = 97, MinCompletionPercent = 90, MaxCompletionPercent = 99;

    public const long DurationToleranceMs = 2_000;
    public const double DurationToleranceFraction = 0.01;
    /// <summary>Records written before Phase 3C only have the fraction, so their duration is an estimate and gets a wider tolerance.</summary>
    public const double EstimatedDurationToleranceFraction = 0.05;
    public static readonly long ModifiedToleranceTicks = TimeSpan.TicksPerSecond * 2;     // some file systems store 2 s timestamps

    public static int ClampPercent(int percent) => Math.Clamp(percent, MinCompletionPercent, MaxCompletionPercent);

    public static string NormalizePath(string? path) => BookmarkRules.NormalizePath(path);

    /// <summary>Playback time at which media of this length counts as watched.</summary>
    public static long CompletionMs(long durationMs, int percent) => (long)(Math.Max(0, durationMs) * (ClampPercent(percent) / 100.0));

    /// <summary>
    /// Decides what a playback position means.
    /// <paramref name="natural"/> is true when the media has played on its own for a while since the last seek; a position reached
    /// only by seeking never counts as having watched the end. <paramref name="ended"/> is true when the engine reported the end.
    /// </summary>
    public static CheckpointKind Classify(long timeMs, long durationMs, int percent, bool natural, bool ended)
    {
        if (durationMs < MinMediaMs || timeMs < 0) return CheckpointKind.Ignore;           // unknown duration, or too short to bother
        if (ended) return CheckpointKind.Complete;
        if (timeMs >= CompletionMs(durationMs, percent)) return natural ? CheckpointKind.Complete : CheckpointKind.Ignore;
        if (timeMs < MinResumeMs) return CheckpointKind.Ignore;
        return CheckpointKind.Save;
    }

    /// <summary>Best known length of the media a record was made for (0 = unknown). Older records are estimated from time and fraction.</summary>
    public static long SavedDuration(ResumePoint p)
    {
        if (p.DurationMs > 0) return p.DurationMs;
        return p.Position > 0.001 && p.Position < 1 && p.TimeMs > 0 ? (long)(p.TimeMs / p.Position) : 0;
    }

    public static bool DurationChanged(ResumePoint p, long currentMs)
    {
        long saved = SavedDuration(p);
        if (saved <= 0 || currentMs <= 0) return false;
        double fraction = p.DurationMs > 0 ? DurationToleranceFraction : EstimatedDurationToleranceFraction;
        double tolerance = Math.Max(DurationToleranceMs, saved * fraction);
        return Math.Abs(saved - currentMs) > tolerance;
    }

    /// <summary>
    /// Validates a saved position against the media that is really open and returns the timestamp to seek to.
    /// The exact saved time is preferred; the saved fraction is only a fallback for records that lack it.
    /// </summary>
    public static bool TryResolveTarget(ResumePoint p, long currentDurationMs, int percent, out long targetMs, out ResumeSkip skip)
    {
        targetMs = 0; skip = ResumeSkip.None;
        if (currentDurationMs <= 0) { skip = ResumeSkip.UnknownDuration; return false; }
        if (DurationChanged(p, currentDurationMs)) { skip = ResumeSkip.DurationChanged; return false; }
        long t = p.TimeMs;
        if (t <= 0 && double.IsFinite(p.Position) && p.Position > 0) t = (long)(p.Position * currentDurationMs);
        if (t <= 0) { skip = ResumeSkip.Invalid; return false; }
        if (t >= CompletionMs(currentDurationMs, percent)) { skip = ResumeSkip.NearEnd; return false; }
        targetMs = Math.Min(t, Math.Max(0, currentDurationMs - EndGuardMs));
        return true;
    }

    /// <summary>Compares the stored size and modified time with the file as it is now. Records without metadata (older files) are Unknown.</summary>
    public static FileCheck CompareFile(ResumePoint p, FileFingerprint? now)
    {
        if (now is not { } f) return FileCheck.Unknown;
        if (p.FileSize <= 0 && p.FileModifiedUtcTicks <= 0) return FileCheck.Unknown;
        if (p.FileSize > 0 && p.FileSize != f.Size) return FileCheck.Changed;
        if (p.FileModifiedUtcTicks > 0 && Math.Abs(p.FileModifiedUtcTicks - f.ModifiedUtcTicks) > ModifiedToleranceTicks) return FileCheck.Changed;
        return FileCheck.Unchanged;
    }

    public static string DescribeWhen(DateTime when, DateTime now)
    {
        if (when == default) return "Unknown";
        string time = when.ToString("HH:mm", CultureInfo.CurrentCulture);
        int days = (now.Date - when.Date).Days;
        if (days == 0) return "Today, " + time;
        if (days == 1) return "Yesterday, " + time;
        return when.ToString("dd MMM yyyy", CultureInfo.CurrentCulture) + ", " + time;
    }

    /// <summary>"35%". Rounded down so a file that is 99.6% watched is not shown as 100%.</summary>
    public static string PercentText(double fraction) =>
        (double.IsFinite(fraction) ? (int)Math.Floor(Math.Clamp(fraction, 0, 1) * 100) : 0).ToString(CultureInfo.InvariantCulture) + "%";
}
