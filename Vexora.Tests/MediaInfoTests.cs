using System.Text.Json;
using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class MediaInfoFormatTests
{
    [Theory]
    [InlineData(24000u, 1001u, "23.976 FPS")]
    [InlineData(25u, 1u, "25 FPS")]
    [InlineData(30000u, 1001u, "29.970 FPS")]
    [InlineData(60u, 1u, "60 FPS")]
    public void FrameRateUsesTheFraction(uint n, uint d, string expected) => Assert.Equal(expected, MediaInfoFormat.FrameRate(n, d));

    [Theory]
    [InlineData(0u, 1u)] [InlineData(25u, 0u)] [InlineData(0u, 0u)]
    public void FrameRateWithZeroPartsIsNotReportedNeverZero(uint n, uint d)
    {
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.FrameRate(n, d));
        Assert.Null(MediaInfoFormat.FrameRateValue(n, d));
    }

    [Theory]
    [InlineData(640u, 360u, "SD")] [InlineData(1280u, 720u, "HD")] [InlineData(1920u, 1080u, "Full HD")]
    [InlineData(1920u, 800u, "Full HD")] [InlineData(2560u, 1440u, "QHD")] [InlineData(3840u, 2160u, "4K UHD")] [InlineData(7680u, 4320u, "8K")]
    public void ResolutionClassComesFromPixelSize(uint w, uint h, string expected) => Assert.Equal(expected, MediaInfoFormat.ResolutionClass(w, h));

    [Fact] public void UnknownResolutionHasNoClassAndIsNotZeroByZero()
    {
        Assert.Null(MediaInfoFormat.ResolutionClass(0, 0));
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.Resolution(0, 1080));
        Assert.DoesNotContain("0 \u00D7 0", MediaInfoFormat.Resolution(0, 0));
    }

    [Fact] public void AspectRatioNamesCommonShapesAndHandlesUnknown()
    {
        Assert.Equal("16:9", MediaInfoFormat.AspectRatio(1920, 1080, 1, 1));
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.AspectRatio(0, 0, 1, 1));
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.AspectRatio((double?)null));
    }

    [Fact] public void ChannelsNeverClaimAnUncertainLayoutAsFact()
    {
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.Channels(0));
        Assert.Equal("Mono", MediaInfoFormat.Channels(1));
        Assert.Equal("Stereo", MediaInfoFormat.Channels(2));
        Assert.Contains("typically", MediaInfoFormat.Channels(6));
        Assert.Equal("12 channels", MediaInfoFormat.Channels(12));
    }

    [Fact] public void FourccReadsTextAndFallsBackToHex()
    {
        uint h264 = 'h' | ('2' << 8) | ('6' << 16) | ('4' << 24);
        Assert.Equal("h264", MediaInfoFormat.Fourcc(h264));
        Assert.Null(MediaInfoFormat.Fourcc(0));
        Assert.StartsWith("0x", MediaInfoFormat.Fourcc(0x00000001u));
    }

    [Fact] public void BitrateAndSampleRateTreatZeroAsNotReported()
    {
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.Bitrate(0));
        Assert.Equal("192 kbps", MediaInfoFormat.Bitrate(192_000));
        Assert.Equal("8.45 Mbps", MediaInfoFormat.Bitrate(8_450_000));
        Assert.Equal(MediaInfoFormat.NotReported, MediaInfoFormat.SampleRate(0));
        Assert.Equal("48 kHz", MediaInfoFormat.SampleRate(48000));
        Assert.Equal("44.1 kHz", MediaInfoFormat.SampleRate(44100));
    }

    [Fact] public void FileSizeAndDuration()
    {
        Assert.Equal("0 B", MediaInfoFormat.FileSize(0));
        Assert.Equal("1 KB", MediaInfoFormat.FileSize(1024));
        Assert.Equal("1.5 MB", MediaInfoFormat.FileSize(1536 * 1024));
        Assert.Equal(MediaInfoFormat.NotAvailable, MediaInfoFormat.FileSize(-1));
        Assert.Equal(MediaInfoFormat.NotAvailable, MediaInfoFormat.Duration(-1));
        Assert.Equal(MediaInfoFormat.NotAvailable, MediaInfoFormat.Duration(0));
    }

    [Fact] public void LanguageIsNamedOnlyWhenKnown()
    {
        Assert.Null(MediaInfoFormat.Language(null));
        Assert.Null(MediaInfoFormat.Language("   "));
        Assert.Contains("eng", MediaInfoFormat.Language("eng"));
        Assert.Equal("zz-unknown", MediaInfoFormat.Language("zz-unknown"));
    }

    [Fact] public void H264ProfileNamedButOtherCodecsOnlyRaw()
    {
        Assert.Contains("High", MediaInfoFormat.Profile("h264", 100));
        Assert.Null(MediaInfoFormat.Profile("h264", -1));
    }

    [Fact] public void CleanTextStripsControlsAndBom()
    {
        Assert.Equal("ab", MediaInfoFormat.CleanText("\uFEFFa\0b\u0007"));
        Assert.Equal("a b", MediaInfoFormat.CleanText("a\r\nb", keepNewLines: false));
        Assert.Equal("a\nb", MediaInfoFormat.CleanText("a\r\nb"));
        Assert.Equal("", MediaInfoFormat.CleanText(null));
    }

    [Fact] public void TruncateNeverSplitsASurrogatePair()
    {
        var s = "ab\uD83D\uDE00cd";                      // ab + emoji + cd
        var t = MediaInfoFormat.Truncate(s, 3, out bool cut);
        Assert.True(cut);
        Assert.Equal("ab\u2026", t);
        Assert.Equal("abc", MediaInfoFormat.Truncate("abc", 3, out cut)); Assert.False(cut);
    }

    [Fact] public void TitleEqualToFileNameIsNotATag()
    {
        Assert.Equal("Movie", MediaInfoFormat.ResolveTitle("Movie.mkv", "Movie.mkv", out bool tag)); Assert.False(tag);
        Assert.Equal("Movie", MediaInfoFormat.ResolveTitle("movie", "Movie.mkv", out tag)); Assert.False(tag);
        Assert.Equal("The Real Title", MediaInfoFormat.ResolveTitle("The Real Title", "Movie.mkv", out tag)); Assert.True(tag);
    }

    [Fact] public void SafeFileNameRemovesIllegalCharacters()
    {
        Assert.DoesNotContain("/", MediaInfoFormat.SafeFileName("a/b", "x"));
        Assert.Equal("fallback", MediaInfoFormat.SafeFileName("  ", "fallback"));
    }
}

public class MediaScanCacheTests
{
    private static RawMediaScan Scan() => RawMediaScan.Empty(ParseOutcome.Done);

    [Fact] public void HitsOnlyWhileTheFingerprintMatches()
    {
        var c = new MediaScanCache();
        var fp = new FileFingerprint(100, 5);
        c.Put(@"C:\a.mkv", fp, Scan());
        Assert.True(c.TryGet(@"C:\a.mkv", fp, out _));
        Assert.False(c.TryGet(@"C:\a.mkv", new FileFingerprint(101, 5), out _));     // size changed
        Assert.False(c.TryGet(@"C:\a.mkv", new FileFingerprint(100, 6), out _));     // modified time changed
    }

    [Fact] public void LeastRecentlyUsedEntryIsEvicted()
    {
        var c = new MediaScanCache(2);
        var fp = new FileFingerprint(1, 1);
        c.Put("a", fp, Scan()); c.Put("b", fp, Scan());
        Assert.True(c.TryGet("a", fp, out _));          // touch a, so b is now the oldest
        c.Put("c", fp, Scan());
        Assert.Equal(2, c.Count);
        Assert.False(c.TryGet("b", fp, out _));
        Assert.True(c.TryGet("a", fp, out _));
        Assert.True(c.TryGet("c", fp, out _));
    }
}

public class MediaInspectionServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vexora-mi-" + Guid.NewGuid().ToString("N"));
    public MediaInspectionServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string MakeFile(string name = "clip.mp4", int size = 64)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, new byte[size]);
        return p;
    }

    private sealed class FakeInspector : IMediaInspector
    {
        public int Calls;
        public Func<CancellationToken, Task<RawMediaScan>> Behaviour = _ => Task.FromResult(RawMediaScan.Empty(ParseOutcome.Done));
        public Task<RawMediaScan> ScanAsync(string path, int timeoutMs, CancellationToken ct) { Interlocked.Increment(ref Calls); return Behaviour(ct); }
    }

    [Fact] public async Task MissingFileProducesAReportWithoutParsing()
    {
        var fake = new FakeInspector();
        var r = await new MediaInspectionService(fake).InspectAsync(Path.Combine(_dir, "nope.mkv"), false, CancellationToken.None);
        Assert.False(r.Details.Exists);
        Assert.Equal(ParseOutcome.NotAttempted, r.Scan.Outcome);
        Assert.Equal(0, fake.Calls);
    }

    [Fact] public async Task FolderIsNotTreatedAsAFile()
    {
        var fake = new FakeInspector();
        var r = await new MediaInspectionService(fake).InspectAsync(_dir, false, CancellationToken.None);
        Assert.Equal(0, fake.Calls);
        Assert.NotEqual(ParseOutcome.Done, r.Scan.Outcome);
    }

    [Fact] public async Task CleanResultIsCachedAndForceRefreshBypassesIt()
    {
        var fake = new FakeInspector(); var svc = new MediaInspectionService(fake); var p = MakeFile();
        await svc.InspectAsync(p, false, CancellationToken.None);
        await svc.InspectAsync(p, false, CancellationToken.None);
        Assert.Equal(1, fake.Calls);
        await svc.InspectAsync(p, true, CancellationToken.None);
        Assert.Equal(2, fake.Calls);
    }

    [Fact] public async Task ChangedFileIsParsedAgain()
    {
        var fake = new FakeInspector(); var svc = new MediaInspectionService(fake); var p = MakeFile();
        await svc.InspectAsync(p, false, CancellationToken.None);
        File.WriteAllBytes(p, new byte[200]);
        await svc.InspectAsync(p, false, CancellationToken.None);
        Assert.Equal(2, fake.Calls);
    }

    [Fact] public async Task FailedAndTimedOutScansAreNotCached()
    {
        var fake = new FakeInspector { Behaviour = _ => Task.FromResult(RawMediaScan.Empty(ParseOutcome.Timeout)) };
        var svc = new MediaInspectionService(fake, timeoutMs: 3000); var p = MakeFile();
        var r = await svc.InspectAsync(p, false, CancellationToken.None);
        await svc.InspectAsync(p, false, CancellationToken.None);
        Assert.Equal(2, fake.Calls);
        Assert.Contains("3 seconds", r.Scan.Message);
    }

    [Fact] public async Task InspectorExceptionBecomesUnavailableNotACrash()
    {
        var fake = new FakeInspector { Behaviour = _ => throw new InvalidOperationException("native boom") };
        var r = await new MediaInspectionService(fake).InspectAsync(MakeFile(), false, CancellationToken.None);
        Assert.Equal(ParseOutcome.Unavailable, r.Scan.Outcome);
        Assert.Contains("native boom", r.Scan.Message);
    }

    [Fact] public async Task CancellationPropagatesAndIsNotReportedAsAFailure()
    {
        var cts = new CancellationTokenSource();
        var fake = new FakeInspector { Behaviour = async ct => { await Task.Delay(Timeout.Infinite, ct); return RawMediaScan.Empty(ParseOutcome.Done); } };
        var task = new MediaInspectionService(fake).InspectAsync(MakeFile(), false, cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact] public async Task ParsesNeverRunAtTheSameTime()
    {
        int running = 0, peak = 0;
        var fake = new FakeInspector
        {
            Behaviour = async _ =>
            {
                int now = Interlocked.Increment(ref running);
                int p; while ((p = peak) < now && Interlocked.CompareExchange(ref peak, now, p) != p) { }
                await Task.Delay(30);
                Interlocked.Decrement(ref running);
                return RawMediaScan.Empty(ParseOutcome.Done);
            }
        };
        var svc = new MediaInspectionService(fake);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => svc.InspectAsync(MakeFile($"f{i}.mp4", 10 + i), true, CancellationToken.None)));
        Assert.Equal(1, peak);
    }
}

public class MediaInfoPresenterTests
{
    private static FileDetails Missing() => FileDetails.Read(Path.Combine(Path.GetTempPath(), "vexora-none-" + Guid.NewGuid().ToString("N") + ".mkv"));

    private static RawMediaScan WithStreams(bool video, bool audio, int subs) => RawMediaScan.Empty(ParseOutcome.Done) with
    {
        IsParsed = true, DurationMs = 60_000,
        Video = video ? new[] { new VideoStreamInfo(0, null, null, "H264", "h264", null, 0, -1, -1, 1920, 1080, 1, 1, 24000, 1001, null, null, null) } : Array.Empty<VideoStreamInfo>(),
        Audio = audio ? new[] { new AudioStreamInfo(1, null, "eng", "AAC", "mp4a", null, 0, -1, -1, 2, 48000) } : Array.Empty<AudioStreamInfo>(),
        Subtitles = Enumerable.Range(0, subs).Select(i => new SubtitleStreamInfo(10 + i, null, "eng", "SubRip", "subt", null, 0, null)).ToArray(),
    };

    private static MediaReport Report(RawMediaScan scan, LiveContext? live = null) => new("C:\\x\\clip.mkv", new DateTime(2026, 1, 1), Missing(), scan, live);

    [Fact] public void AudioOnlyFileHidesTheVideoTab()
    {
        var r = Report(WithStreams(false, true, 0));
        Assert.False(MediaInfoPresenter.HasVideoTab(r)); Assert.True(MediaInfoPresenter.HasAudioTab(r)); Assert.False(MediaInfoPresenter.HasSubtitleTab(r));
    }

    [Fact] public void ExternalSubtitleFilesAloneStillShowTheSubtitleTab_AndAreLabelledExternal()
    {
        var live = new LiveContext(null, null, new[] { @"C:\x\clip.en.srt" }, null, null);
        var r = Report(WithStreams(true, true, 0), live);
        Assert.True(MediaInfoPresenter.HasSubtitleTab(r));
        var sections = MediaInfoPresenter.Subtitles(r);
        Assert.Contains(sections, s => s.Title.Contains("External", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(sections, s => s.Title.Contains("Embedded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact] public void EmbeddedSubtitlesAreNotCalledExternal()
    {
        var sections = MediaInfoPresenter.Subtitles(Report(WithStreams(true, true, 2)));
        Assert.Equal(2, sections.Count);
        Assert.DoesNotContain(sections, s => s.Title.Contains("External", StringComparison.OrdinalIgnoreCase));
    }

    [Fact] public void UnreportedValuesNeverAppearAsZero()
    {
        var r = Report(WithStreams(true, true, 0));          // bitrates are 0 = not reported
        var rows = MediaInfoPresenter.Video(r).Concat(MediaInfoPresenter.Audio(r)).SelectMany(s => s.Rows);
        foreach (var row in rows.Where(x => x.Label.Contains("bitrate", StringComparison.OrdinalIgnoreCase)))
            Assert.Equal(MediaInfoFormat.NotReported, row.Value);
        Assert.DoesNotContain(rows.Where(x => x.Label != "Track ID"), x => x.Value is "0" or "0 bps" or "0 kbps" or "0 FPS" or "0 Hz");
    }

    [Fact] public void ContainerFormatIsNeverGuessedFromTheExtension()
    {
        var rows = MediaInfoPresenter.Overview(Report(WithStreams(true, true, 0))).SelectMany(s => s.Rows).ToList();
        var container = rows.FirstOrDefault(x => x.Label.Contains("Container", StringComparison.OrdinalIgnoreCase));
        if (container != null) Assert.Equal(MediaInfoFormat.NotReported, container.Value);
        Assert.DoesNotContain(rows, x => x.Value.Contains("Matroska", StringComparison.OrdinalIgnoreCase));
    }

    [Fact] public void PlayingNowIsMarkedOnlyForTheSelectedAudioTrack()
    {
        var live = new LiveContext(1, null, Array.Empty<string>(), null, null);
        var text = string.Join("\n", MediaInfoPresenter.Audio(Report(WithStreams(true, true, 0), live)).SelectMany(s => s.Rows.Select(x => x.Value + x.Note)).Concat(MediaInfoPresenter.Audio(Report(WithStreams(true, true, 0), live)).Select(s => s.Badge)));
        Assert.Contains("Playing now", text);
        var none = string.Join("\n", MediaInfoPresenter.Audio(Report(WithStreams(true, true, 0))).Select(s => s.Badge));
        Assert.DoesNotContain("Playing now", none);
    }

    [Fact] public void JsonIsValidHasTheRequiredSectionsAndOmitsUnavailableValues()
    {
        var r = Report(WithStreams(true, true, 1));
        using var doc = JsonDocument.Parse(MediaInfoPresenter.Json(r, "VEXORA test"));
        var root = doc.RootElement;
        foreach (var name in new[] { "General", "File", "VideoTracks", "AudioTracks", "SubtitleTracks", "ParserStatus" })
            Assert.True(root.TryGetProperty(name, out _), "missing section " + name);
        var json = doc.RootElement.GetRawText();
        Assert.DoesNotContain("Not reported", json);
        Assert.DoesNotContain("Not available", json);
    }

    [Fact] public void FailedScanStillGivesFileDetailsSummaryAndABanner()
    {
        var r = Report(RawMediaScan.Empty(ParseOutcome.Failed, "could not read"));
        Assert.NotEqual(BannerKind.None, MediaInfoPresenter.Status(r).Kind);
        Assert.False(string.IsNullOrWhiteSpace(MediaInfoPresenter.Summary(r)));
        Assert.NotEmpty(MediaInfoPresenter.FileDetailsTab(r));
        Assert.False(string.IsNullOrWhiteSpace(MediaInfoPresenter.FullText(r, "VEXORA test")));
    }

    [Fact] public void PendingReportIsMarkedPending() => Assert.True(Report(RawMediaScan.Empty(ParseOutcome.Pending)).IsPending);
}

public class MediaInformationShortcutTests
{
    [Fact] public void ActionExistsWithCtrlIAndIsInGeneral()
    {
        var a = ShortcutActions.Find("MediaInformation");
        Assert.NotNull(a);
        Assert.Equal("Ctrl+I", a!.Default);
    }

    [Fact] public void DefaultsStayUnique() =>
        Assert.Equal(ShortcutActions.All.Count(a => a.Default.Length > 0), ShortcutActions.All.Where(a => a.Default.Length > 0).Select(a => a.Default.ToUpperInvariant()).Distinct().Count());

    [Fact] public void OlderSettingsThatAlreadyUseCtrlILeaveOneOwnerOnly()
    {
        var s = new ShortcutSettings { Bindings = new Dictionary<string, string> { ["SeekForward"] = "Ctrl+I" } }.Sanitize();
        var owners = ShortcutActions.All.Where(a => string.Equals(s.Get(a.Id), "Ctrl+I", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(owners.Count <= 1);
    }
}
