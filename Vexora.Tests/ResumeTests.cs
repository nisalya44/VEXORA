using System.Text.Json;
using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class ResumeRulesTests
{
    private const long Min = 60_000, Hour = 3_600_000;

    [Fact] public void TooShortMediaIsIgnored() => Assert.Equal(CheckpointKind.Ignore, ResumeRules.Classify(15_000, 20_000, 97, true, false));
    [Fact] public void UnknownDurationIsIgnored() => Assert.Equal(CheckpointKind.Ignore, ResumeRules.Classify(50_000, 0, 97, true, false));
    [Fact] public void FirstSecondsAreNotWorthResuming() => Assert.Equal(CheckpointKind.Ignore, ResumeRules.Classify(9_000, Hour, 97, true, false));
    [Fact] public void MiddleIsSaved() => Assert.Equal(CheckpointKind.Save, ResumeRules.Classify(45 * Min, Hour * 2, 97, true, false));
    [Fact] public void NearEndByPlayingCompletes() => Assert.Equal(CheckpointKind.Complete, ResumeRules.Classify((long)(Hour * 0.98), Hour, 97, true, false));
    [Fact] public void NearEndByTemporarySeekIsNotCompletion() => Assert.Equal(CheckpointKind.Ignore, ResumeRules.Classify((long)(Hour * 0.98), Hour, 97, false, false));
    [Fact] public void EngineEndCompletes() => Assert.Equal(CheckpointKind.Complete, ResumeRules.Classify(Hour, Hour, 97, false, true));
    [Fact] public void ThresholdIsClampedToSaneRange() { Assert.Equal(90, ResumeRules.ClampPercent(10)); Assert.Equal(99, ResumeRules.ClampPercent(100)); Assert.Equal(95, ResumeRules.ClampPercent(95)); }
    [Fact] public void ThresholdChangesWhereCompletionStarts() => Assert.Equal(CheckpointKind.Complete, ResumeRules.Classify((long)(Hour * 0.92), Hour, 90, true, false));

    [Fact] public void TargetUsesExactTimeAndNeverSeeksPastEnd()
    {
        var p = new ResumePoint { Path = "a", TimeMs = 45 * Min, Position = 0.5, DurationMs = Hour * 2 };
        Assert.True(ResumeRules.TryResolveTarget(p, Hour * 2, 97, out long t, out _));
        Assert.Equal(45 * Min, t);
    }
    [Fact] public void TargetBeyondCompletionIsRefused()
    {
        var p = new ResumePoint { Path = "a", TimeMs = (long)(Hour * 0.99), DurationMs = Hour };
        Assert.False(ResumeRules.TryResolveTarget(p, Hour, 97, out _, out var skip));
        Assert.Equal(ResumeSkip.NearEnd, skip);
    }
    [Fact] public void ChangedDurationIsRefused()
    {
        var p = new ResumePoint { Path = "a", TimeMs = 30 * Min, DurationMs = Hour };
        Assert.False(ResumeRules.TryResolveTarget(p, Hour / 2, 97, out _, out var skip));
        Assert.Equal(ResumeSkip.DurationChanged, skip);
    }
    [Fact] public void SmallDurationJitterIsTolerated()
    {
        var p = new ResumePoint { Path = "a", TimeMs = 30 * Min, DurationMs = Hour };
        Assert.True(ResumeRules.TryResolveTarget(p, Hour + 800, 97, out _, out _));
    }
    [Fact] public void UnknownCurrentDurationIsRefusedSafely()
    {
        var p = new ResumePoint { Path = "a", TimeMs = 30 * Min, DurationMs = Hour };
        Assert.False(ResumeRules.TryResolveTarget(p, 0, 97, out _, out var skip));
        Assert.Equal(ResumeSkip.UnknownDuration, skip);
    }
    [Fact] public void OlderRecordWithOnlyFractionStillResumes()
    {
        var p = new ResumePoint { Path = "a", TimeMs = 30 * Min, Position = 0.5 };       // duration estimated: 1 hour
        Assert.True(ResumeRules.TryResolveTarget(p, Hour, 97, out long t, out _));
        Assert.Equal(30 * Min, t);
        Assert.False(ResumeRules.TryResolveTarget(p, Hour * 3, 97, out _, out _));       // a very different length: not trusted
    }

    [Fact] public void FileMetadataComparison()
    {
        var p = new ResumePoint { FileSize = 1000, FileModifiedUtcTicks = 5_000_000_000 };
        Assert.Equal(FileCheck.Unchanged, ResumeRules.CompareFile(p, new FileFingerprint(1000, 5_000_000_000 + 10_000_000)));
        Assert.Equal(FileCheck.Changed, ResumeRules.CompareFile(p, new FileFingerprint(1001, 5_000_000_000)));
        Assert.Equal(FileCheck.Changed, ResumeRules.CompareFile(p, new FileFingerprint(1000, 5_000_000_000 + 600_000_000)));
        Assert.Equal(FileCheck.Unknown, ResumeRules.CompareFile(p, null));
        Assert.Equal(FileCheck.Unknown, ResumeRules.CompareFile(new ResumePoint(), new FileFingerprint(1, 1)));     // older record: no metadata
    }

    [Fact] public void PercentIsRoundedDown() { Assert.Equal("99%", ResumeRules.PercentText(0.996)); Assert.Equal("0%", ResumeRules.PercentText(double.NaN)); }
    [Fact] public void WhenIsReadable()
    {
        var now = new DateTime(2026, 12, 19, 20, 0, 0);
        Assert.StartsWith("Today", ResumeRules.DescribeWhen(now.AddHours(-2), now));
        Assert.StartsWith("Yesterday", ResumeRules.DescribeWhen(now.AddDays(-1), now));
    }
}

public class SessionResumeTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0);
    private const long Hour = 3_600_000, Min = 60_000;
    private static string P(string n) => Path.Combine(Path.GetTempPath(), "vexora-tests", n);
    private static CheckpointOutcome Save(SessionState s, string path, long time, long dur = 2 * Hour, bool natural = true, bool ended = false) =>
        s.Checkpoint(path, time, dur, new FileFingerprint(123, 456), 97, natural, ended, Now);

    [Fact] public void EachFileKeepsItsOwnPosition()
    {
        var s = new SessionState();
        Save(s, P("movie-a.mkv"), 45 * Min); Save(s, P("movie-b.mkv"), 72 * Min); Save(s, P("lecture-a.mp4"), 32 * Min);
        Assert.Equal(3, s.ResumePoints.Count);
        Assert.Equal(45 * Min, s.FindResume(P("movie-a.mkv"))!.TimeMs);
        Assert.Equal(72 * Min, s.FindResume(P("movie-b.mkv"))!.TimeMs);
    }
    [Fact] public void SameFileNameInDifferentFoldersStaysSeparate()
    {
        var s = new SessionState();
        Save(s, P("x/movie.mkv"), 20 * Min); Save(s, P("y/movie.mkv"), 50 * Min);
        Assert.Equal(2, s.ResumePoints.Count);
        Assert.Equal(20 * Min, s.FindResume(P("x/movie.mkv"))!.TimeMs);
    }
    [Fact] public void PathMatchingIgnoresCase()
    {
        var s = new SessionState();
        Save(s, P("Movie.MKV"), 20 * Min); Save(s, P("movie.mkv"), 30 * Min);
        Assert.Equal(1, s.ResumePoints.Count);
        Assert.Equal(30 * Min, s.FindResume(P("MOVIE.mkv"))!.TimeMs);
    }
    [Fact] public void BarelyMovedCheckpointDoesNotRewrite()
    {
        var s = new SessionState();
        Assert.Equal(CheckpointOutcome.Saved, Save(s, P("a.mkv"), 20 * Min));
        Assert.Equal(CheckpointOutcome.Unchanged, Save(s, P("a.mkv"), 20 * Min + 500));
        Assert.Equal(CheckpointOutcome.Saved, Save(s, P("a.mkv"), 21 * Min));
    }
    [Fact] public void UnconfirmedNearEndKeepsPreviousPosition()
    {
        var s = new SessionState();
        Save(s, P("a.mkv"), 40 * Min);
        Assert.Equal(CheckpointOutcome.Ignored, Save(s, P("a.mkv"), (long)(2 * Hour * 0.99), natural: false));
        Assert.Equal(40 * Min, s.FindResume(P("a.mkv"))!.TimeMs);
        Assert.False(s.FindResume(P("a.mkv"))!.Completed);
    }
    [Fact] public void CompletionLeavesContinueWatchingButKeepsRecord()
    {
        var s = new SessionState();
        Save(s, P("a.mkv"), 40 * Min);
        Assert.Equal(CheckpointOutcome.Completed, Save(s, P("a.mkv"), (long)(2 * Hour * 0.98)));
        Assert.Empty(s.ContinueWatching());
        Assert.True(s.FindResume(P("a.mkv"))!.Completed);
    }
    [Fact] public void RewatchingACompletedFileMakesItUnfinishedAgain()
    {
        var s = new SessionState();
        Save(s, P("a.mkv"), (long)(2 * Hour * 0.98));
        Assert.Equal(CheckpointOutcome.Saved, Save(s, P("a.mkv"), 15 * Min));
        Assert.Equal(1, s.ContinueWatching().Count);
    }
    [Fact] public void MarkFinishedAndRemoveDoNotTouchBookmarks()
    {
        var s = new SessionState();
        Save(s, P("a.mkv"), 40 * Min);
        s.AddBookmark(P("a.mkv"), 5 * Min, "intro", "", out _);
        Assert.True(s.MarkFinished(P("a.mkv"), 2 * Hour, Now));
        Assert.Empty(s.ContinueWatching());
        Assert.True(s.ClearResume(P("a.mkv")));
        Assert.Equal(1, s.Bookmarks.Count);
    }
    [Fact] public void ClearAllLeavesBookmarks()
    {
        var s = new SessionState();
        Save(s, P("a.mkv"), 40 * Min); Save(s, P("b.mkv"), 50 * Min);
        s.AddBookmark(P("a.mkv"), 5 * Min, "x", "", out _);
        Assert.Equal(2, s.ClearAllResume());
        Assert.Empty(s.ResumePoints);
        Assert.Equal(1, s.Bookmarks.Count);
    }
    [Fact] public void RecordCountIsCappedAndFinishedGoFirst()
    {
        var s = new SessionState();
        Save(s, P("done.mkv"), (long)(2 * Hour * 0.98));
        for (int i = 0; i < SessionState.MaxResumePoints + 5; i++) Save(s, P($"f{i}.mkv"), 20 * Min);
        Assert.Equal(SessionState.MaxResumePoints, s.ResumePoints.Count);
        Assert.Null(s.FindResume(P("done.mkv")));
    }

    [Fact] public void OlderSettingsFileStillLoadsAndKeepsItsRecords()
    {
        // a Phase 3B file: no DurationMs, LastPlayedAt, FileSize, Completed ...
        string json = "{\"ResumePoints\":[{\"Path\":\"" + P("old.mkv").Replace("\\", "\\\\") + "\",\"Position\":0.25,\"TimeMs\":600000,\"SavedAt\":\"2026-11-01T10:00:00\"}],\"PanelTab\":4}";
        var s = JsonSerializer.Deserialize<SessionState>(json)!.Sanitize();
        var r = s.FindResume(P("old.mkv"))!;
        Assert.Equal(600_000, r.TimeMs);
        Assert.Equal(0, r.DurationMs);
        Assert.False(r.Completed);
        Assert.Equal(new DateTime(2026, 11, 1, 10, 0, 0), r.LastPlayedAt);   // taken from SavedAt, not replaced by a default
        Assert.Equal(1, s.ContinueWatching().Count);
        Assert.Equal(2_400_000, ResumeRules.SavedDuration(r));               // estimated from time and fraction
        Assert.Equal(4, s.PanelTab);
    }
    [Fact] public void DamagedRecordsAreDroppedOrRepaired()
    {
        var s = new SessionState();
        s.ResumePoints.Add(new ResumePoint { Path = "", TimeMs = 5000, Position = 0.5 });
        s.ResumePoints.Add(new ResumePoint { Path = P("nan.mkv"), TimeMs = -5, Position = double.NaN });
        s.ResumePoints.Add(new ResumePoint { Path = P("ok.mkv"), TimeMs = 90_000, Position = 7 });
        s.ResumePoints.Add(new ResumePoint { Path = P("OK.mkv"), TimeMs = 10, Position = 0.1 });
        s.Sanitize();
        Assert.Equal(1, s.ResumePoints.Count);
        Assert.Equal(90_000, s.ResumePoints[0].TimeMs);
        Assert.True(s.ResumePoints[0].Completed);                             // a fraction of 1 or more means finished
    }
    [Fact] public void PanelTabRangeIncludesContinueWatching()
    {
        var s = new SessionState { PanelTab = 5 }; s.Sanitize();
        Assert.Equal(5, s.PanelTab);
        s.PanelTab = 99; s.Sanitize();
        Assert.Equal(SessionState.MaxPanelTab, s.PanelTab);
    }
}

public class PlaybackSettingsTests
{
    [Fact] public void NewSettingsHaveSafeDefaultsAndAreSanitized()
    {
        var p = JsonSerializer.Deserialize<PlaybackSettings>("{\"ResumeMode\":1}")!.Sanitize();      // an older file
        Assert.Equal(1, p.ResumeMode);
        Assert.Equal(97, p.CompletionPercent);
        Assert.False(p.KeepResumeOnStop);
        p.CompletionPercent = 5; p.Sanitize();
        Assert.Equal(90, p.CompletionPercent);
    }
    [Fact] public void ResettingPreferencesLeavesSessionData()
    {
        var a = new AppSettings();
        a.Session.Checkpoint(Path.Combine(Path.GetTempPath(), "r.mkv"), 20 * 60_000, 3_600_000, null, 97, true, false, DateTime.Now);
        a.Session.AddBookmark(Path.Combine(Path.GetTempPath(), "r.mkv"), 1000, "b", "", out _);
        a.Playback = new PlaybackSettings();
        a.Sanitize();
        Assert.Equal(1, a.Session.ResumePoints.Count);
        Assert.Equal(1, a.Session.Bookmarks.Count);
    }
    [Fact] public void ImportingPreferencesKeepsResumeRecordsAndBookmarks()
    {
        var current = new AppSettings();
        var f = Path.Combine(Path.GetTempPath(), "i.mkv");
        current.Session.Checkpoint(f, 20 * 60_000, 3_600_000, null, 97, true, false, DateTime.Now);
        current.Session.AddBookmark(f, 1000, "b", "", out _);
        string json = PreferencesBackup.Export(new AppSettings(), "test");
        Assert.True(PreferencesBackup.TryImport(json, current, out var result, out _, out _));
        Assert.Equal(1, result!.Session.ResumePoints.Count);
        Assert.Equal(1, result.Session.Bookmarks.Count);
    }
}
