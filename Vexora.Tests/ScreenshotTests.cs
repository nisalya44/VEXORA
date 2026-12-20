using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ScreenshotNamingTests
{
    [Fact] public void FileNameUsesTitleAndTimestamp() =>
        Assert.Equal("Movie_Name_20261220_103045.png", ScreenshotNaming.BuildFileName("Movie Name", new DateTime(2026, 12, 20, 10, 30, 45)));

    [Theory]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("  .hidden. ", "hidden")]
    [InlineData("", "Screenshot")]
    [InlineData(null, "Screenshot")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("a   b", "a_b")]
    public void SanitizeMakesNamesSafe(string? input, string expected) => Assert.Equal(expected, ScreenshotNaming.Sanitize(input));

    [Fact] public void SanitizeBoundsLength() => Assert.True(ScreenshotNaming.Sanitize(new string('x', 500)).Length <= 80);

    [Fact] public void UniquePathAddsIncrementingSuffix()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { Path.Combine("d", "A_1.png"), Path.Combine("d", "A_1_2.png") };
        Assert.Equal(Path.Combine("d", "A_1_3.png"), ScreenshotNaming.UniquePath("d", "A_1.png", taken.Contains));
        Assert.Equal(Path.Combine("d", "B.png"), ScreenshotNaming.UniquePath("d", "B.png", taken.Contains));
    }

    [Fact] public void UniquePathFallsBackToRandomWhenEverythingIsTaken()
    {
        var p = ScreenshotNaming.UniquePath("d", "A.png", _ => true);
        Assert.EndsWith(".png", p);
    }
}

public class ScreenshotPathTests
{
    private static string Root => Path.Combine(Path.GetTempPath(), "vexora_shots_root");

    [Fact] public void FileInsideFolderIsAccepted() => Assert.True(ScreenshotPaths.IsInsideFolder(Path.Combine(Root, "a.png"), Root));
    [Fact] public void FolderItselfIsNotAFile() => Assert.False(ScreenshotPaths.IsInsideFolder(Root, Root));
    [Fact] public void ParentTraversalIsRejected() => Assert.False(ScreenshotPaths.IsInsideFolder(Path.Combine(Root, "..", "other.png"), Root));
    [Fact] public void SiblingWithSamePrefixIsRejected() => Assert.False(ScreenshotPaths.IsInsideFolder(Root + "2" + Path.DirectorySeparatorChar + "a.png", Root));
    [Fact] public void EmptyInputIsRejected() { Assert.False(ScreenshotPaths.IsInsideFolder("", Root)); Assert.False(ScreenshotPaths.IsInsideFolder("a.png", "")); }
    [Fact] public void DefaultFolderEndsWithVexoraScreenshots() => Assert.EndsWith(Path.Combine("VEXORA", "Screenshots"), ScreenshotPaths.DefaultFolder());
    [Theory] [InlineData("a.PNG", true)] [InlineData("a.jpeg", true)] [InlineData("a.txt", false)] [InlineData("a", false)]
    public void ImageExtensions(string p, bool ok) => Assert.Equal(ok, ScreenshotPaths.HasImageExtension(p));
}

public class ScreenshotCatalogTests
{
    [Fact] public void RoundTripKeepsEverything()
    {
        var c = new ScreenshotCatalog { CaptureFolder = @"D:\Shots" };
        c.Items.Add(new ScreenshotRecord { ImagePath = Path.GetFullPath("x.png"), SourcePath = "m.mkv", TimestampMs = 2732000, DurationMs = 9000000, Width = 1920, Height = 1080, FileSize = 123, Title = "T", Notes = "N", Tags = { "a", "b" }, Favorite = true });
        var back = ScreenshotJson.TryParse(ScreenshotJson.Serialize(c))!;
        var r = Assert.Single(back.Items);
        Assert.Equal(2732000, r.TimestampMs); Assert.Equal(1920, r.Width); Assert.True(r.Favorite); Assert.Equal(new[] { "a", "b" }, r.Tags);
        Assert.Equal(@"D:\Shots", back.CaptureFolder);
    }

    [Fact] public void MissingFieldsGetDefaults()
    {
        var c = ScreenshotJson.TryParse("{\"Items\":[{\"ImagePath\":\"a.png\"}]}")!;
        var r = Assert.Single(c.Items);
        Assert.Null(r.TimestampMs); Assert.Equal(0, r.Width); Assert.False(string.IsNullOrEmpty(r.Id)); Assert.Empty(r.Tags);
    }

    [Fact] public void UnknownFieldsAreIgnored() => Assert.NotNull(ScreenshotJson.TryParse("{\"Items\":[],\"Future\":42}"));
    [Theory] [InlineData("")] [InlineData("not json")] [InlineData("[1,2")] public void DamagedTextGivesNull(string t) => Assert.Null(ScreenshotJson.TryParse(t));

    [Fact] public void SanitizeDropsBadRecordsAndDuplicates()
    {
        var c = new ScreenshotCatalog();
        c.Items.Add(new ScreenshotRecord { Id = "1", ImagePath = "a.png" });
        c.Items.Add(new ScreenshotRecord { Id = "1", ImagePath = "b.png" });          // duplicate id: gets a new one
        c.Items.Add(new ScreenshotRecord { Id = "3", ImagePath = "A.PNG" });          // same image again (case-insensitive on Windows paths we normalise; kept distinct on Linux)
        c.Items.Add(new ScreenshotRecord { Id = "4", ImagePath = "  " });             // no path
        c.Sanitize();
        Assert.DoesNotContain(c.Items, i => string.IsNullOrWhiteSpace(i.ImagePath));
        Assert.Equal(c.Items.Count, c.Items.Select(i => i.Id).Distinct().Count());
    }

    [Fact] public void SanitizeClampsValuesAndTags()
    {
        var c = new ScreenshotCatalog();
        c.Items.Add(new ScreenshotRecord { ImagePath = "a.png", Width = -5, Height = -1, FileSize = -9, TimestampMs = -1, DurationMs = 0, Title = new string('t', 999), Tags = new() { " x ", "X", "", new string('y', 99) } });
        c.Sanitize();
        var r = c.Items[0];
        Assert.Equal(0, r.Width); Assert.Equal(0, r.FileSize); Assert.Null(r.TimestampMs); Assert.Null(r.DurationMs);
        Assert.Equal(200, r.Title!.Length);
        Assert.Equal(2, r.Tags.Count); Assert.Equal("x", r.Tags[0]); Assert.Equal(40, r.Tags[1].Length);
    }

    [Fact] public void TimestampZeroIsKept() { var c = new ScreenshotCatalog(); c.Items.Add(new ScreenshotRecord { ImagePath = "a.png", TimestampMs = 0 }); Assert.Equal(0, c.Sanitize().Items[0].TimestampMs); }
    [Fact] public void ShortcutActionIsRegisteredWithUniqueDefault()
    {
        var a = ShortcutActions.Find("CaptureScreenshot");
        Assert.NotNull(a); Assert.Equal("Ctrl+Shift+S", a!.Default);
        Assert.Equal(ShortcutActions.All.Count(x => x.Default.Length > 0), ShortcutActions.All.Where(x => x.Default.Length > 0).Select(x => x.Default.ToUpperInvariant()).Distinct().Count());
    }
}

internal sealed class MemoryStore : IScreenshotStore
{
    public string CaptureFolder { get; set; } = "";
    public List<ScreenshotRecord> Items { get; } = new();
    public bool Full;
    public Task LoadAsync() => Task.CompletedTask;
    public IReadOnlyList<ScreenshotRecord> Snapshot() => Items.ToList();
    public Task<bool> AddAsync(ScreenshotRecord r) { if (Full) return Task.FromResult(false); lock (Items) Items.Add(r); return Task.FromResult(true); }
}

internal sealed class FakeSource : ISnapshotSource
{
    public bool HasVideo { get; set; } = true;
    public long TimeMs { get; set; } = 2732000;
    public long LengthMs { get; set; } = 9000000;
    public bool Accept = true;
    public int Calls;
    public int DelayMs = 60;                 // the "native" write finishes after the call returned
    public bool WriteEmpty, NeverWrite;
    public bool Snapshot(string path)
    {
        Calls++;
        if (!Accept) return false;
        if (NeverWrite) return true;
        _ = Task.Run(async () =>
        {
            await File.WriteAllBytesAsync(path, Array.Empty<byte>());
            await Task.Delay(DelayMs);
            if (!WriteEmpty) await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3, 4, 5, 6 });
        });
        return true;
    }
}

public sealed class ScreenshotCaptureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vexora_cap_" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private (ScreenshotCaptureService svc, MemoryStore store) Make(Func<string, (int, int)?>? size = null, Func<DateTime>? now = null)
    {
        var store = new MemoryStore { CaptureFolder = _dir };
        var svc = new ScreenshotCaptureService(store, p => size != null ? size(p) : (1920, 1080), now ?? (() => new DateTime(2026, 12, 20, 10, 30, 45))) { ReadyTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(10) };
        return (svc, store);
    }

    [Fact] public async Task CaptureRegistersARealFileWithMetadata()
    {
        var (svc, store) = Make();
        var media = Path.Combine("C:", "Videos", "Movie Name.mkv");
        var r = await svc.CaptureAsync(new FakeSource(), media);
        Assert.True(r.Success, r.Message);
        var rec = Assert.Single(store.Items);
        Assert.True(File.Exists(rec.ImagePath)); Assert.True(rec.FileSize > 0);
        Assert.Equal("Movie_Name_20261220_103045.png", Path.GetFileName(rec.ImagePath));
        Assert.Equal(2732000, rec.TimestampMs); Assert.Equal(9000000, rec.DurationMs);
        Assert.Equal(1920, rec.Width); Assert.Equal("Movie Name", rec.SourceTitle); Assert.Equal(media, rec.SourcePath);
    }

    [Fact] public async Task NoMediaAndNoVideoAreRefusedWithoutTouchingTheEngine()
    {
        var (svc, store) = Make(); var src = new FakeSource();
        Assert.Equal(CaptureFailure.NoMedia, (await svc.CaptureAsync(src, null)).Failure);
        src.HasVideo = false;
        Assert.Equal(CaptureFailure.NoVideo, (await svc.CaptureAsync(src, "a.mp3")).Failure);
        Assert.Equal(0, src.Calls); Assert.Empty(store.Items);
    }

    [Fact] public async Task EngineRefusalLeavesNoFileAndNoRecord()
    {
        var (svc, store) = Make(); var src = new FakeSource { Accept = false };
        var r = await svc.CaptureAsync(src, "a.mkv");
        Assert.Equal(CaptureFailure.Rejected, r.Failure); Assert.Empty(store.Items);
        Assert.False(Directory.Exists(_dir) && Directory.GetFiles(_dir).Length > 0);
    }

    [Fact] public async Task AcceptedButNeverWrittenIsNotReportedAsSaved()
    {
        var (svc, store) = Make(); svc.ReadyTimeout = TimeSpan.FromMilliseconds(200);
        var r = await svc.CaptureAsync(new FakeSource { NeverWrite = true }, "a.mkv");
        Assert.False(r.Success); Assert.Equal(CaptureFailure.FileNotReady, r.Failure); Assert.Empty(store.Items);
    }

    [Fact] public async Task ZeroByteFileIsRejectedAndCleanedUp()
    {
        var (svc, store) = Make(); svc.ReadyTimeout = TimeSpan.FromMilliseconds(300);
        var r = await svc.CaptureAsync(new FakeSource { WriteEmpty = true }, "a.mkv");
        Assert.Equal(CaptureFailure.FileNotReady, r.Failure); Assert.Empty(store.Items);
        await Task.Delay(100);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact] public async Task UnreadableImageIsRejectedAndDeleted()
    {
        var (svc, store) = Make(size: _ => null);
        var r = await svc.CaptureAsync(new FakeSource(), "a.mkv");
        Assert.Equal(CaptureFailure.BadImage, r.Failure); Assert.Empty(store.Items); Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact] public async Task QuickRepeatedCapturesNeverOverwriteEachOther()
    {
        var (svc, store) = Make();      // the fake clock returns the same second every time
        var src = new FakeSource { DelayMs = 20 };
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => svc.CaptureAsync(src, "a.mkv")));
        Assert.All(results, r => Assert.True(r.Success, r.Message));
        Assert.Equal(5, store.Items.Select(i => i.ImagePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(5, Directory.GetFiles(_dir).Length);
    }

    [Fact] public async Task UnknownLengthMeansNoInventedTimestamp()
    {
        var (svc, store) = Make();
        await svc.CaptureAsync(new FakeSource { LengthMs = 0, TimeMs = 0 }, "a.mkv");
        var rec = Assert.Single(store.Items);
        Assert.Null(rec.TimestampMs); Assert.Null(rec.DurationMs);
    }

    [Fact] public async Task UnusableFolderIsReported()
    {
        var file = Path.Combine(Path.GetTempPath(), "vexora_notadir_" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, "x");
        try
        {
            var store = new MemoryStore { CaptureFolder = Path.Combine(file, "sub") };
            var svc = new ScreenshotCaptureService(store, _ => (10, 10));
            var r = await svc.CaptureAsync(new FakeSource(), "a.mkv");
            Assert.Equal(CaptureFailure.BadFolder, r.Failure);
        }
        finally { File.Delete(file); }
    }

    [Fact] public async Task FullCatalogueRemovesTheNewFile()
    {
        var (svc, store) = Make(); store.Full = true;
        var r = await svc.CaptureAsync(new FakeSource(), "a.mkv");
        Assert.Equal(CaptureFailure.StoreFull, r.Failure); Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact] public async Task CanceledCaptureLeavesNothingBehind()
    {
        var (svc, store) = Make(); using var cts = new CancellationTokenSource(); cts.CancelAfter(30);
        var r = await svc.CaptureAsync(new FakeSource { DelayMs = 1500 }, "a.mkv", cts.Token);
        Assert.False(r.Success); Assert.Empty(store.Items);
        await Task.Delay(1700);
    }
}

public sealed class ScreenshotStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vexora_store_" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static ScreenshotRecord Rec(string name) => new() { ImagePath = Path.Combine(Path.GetTempPath(), name), Width = 10, Height = 10, FileSize = 5 };

    [Fact] public async Task SurvivesRestart()
    {
        var a = new ScreenshotStore(_dir); await a.LoadAsync();
        Assert.True(await a.AddAsync(Rec("one.png")));
        var b = new ScreenshotStore(_dir); await b.LoadAsync();
        Assert.Single(b.Snapshot());
    }

    [Fact] public async Task DuplicateImageIsRejected()
    {
        var s = new ScreenshotStore(_dir); await s.LoadAsync();
        Assert.True(await s.AddAsync(Rec("one.png"))); Assert.False(await s.AddAsync(Rec("one.png")));
        Assert.Single(s.Snapshot());
    }

    [Fact] public async Task ManyParallelAddsAllEndUpOnDisk()
    {
        var s = new ScreenshotStore(_dir); await s.LoadAsync();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => s.AddAsync(Rec($"p{i}.png"))));
        var again = new ScreenshotStore(_dir); await again.LoadAsync();
        Assert.Equal(40, again.Snapshot().Count);
    }

    [Fact] public async Task DamagedMainFileFallsBackToBackup()
    {
        var s = new ScreenshotStore(_dir); await s.LoadAsync();
        await s.AddAsync(Rec("one.png")); await s.AddAsync(Rec("two.png"));        // second save creates the .bak of the first
        await File.WriteAllTextAsync(s.FilePath, "{ damaged");
        var again = new ScreenshotStore(_dir); await again.LoadAsync();
        Assert.Single(again.Snapshot());
    }

    [Fact] public async Task MissingFileGivesEmptyCatalogueAndDefaultFolder()
    {
        var s = new ScreenshotStore(_dir); await s.LoadAsync();
        Assert.Empty(s.Snapshot()); Assert.Equal(ScreenshotPaths.DefaultFolder(), s.CaptureFolder);
    }

    [Fact] public async Task SettingsFileIsNeverCreatedOrTouched()
    {
        var s = new ScreenshotStore(_dir); await s.LoadAsync(); await s.AddAsync(Rec("one.png"));
        Assert.False(File.Exists(Path.Combine(_dir, "settings.json")));
    }
}
