using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class ScreenshotQueryTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static ScreenshotRecord R(string name, string? src = null, int days = 0, int w = 1920, int h = 1080, bool fav = false, string? notes = null, params string[] tags) => new()
    {
        Id = name, ImagePath = Path.Combine(Path.GetTempPath(), name + ".png"), SourcePath = src, SourceTitle = src == null ? null : Path.GetFileNameWithoutExtension(src),
        CapturedUtc = Now.AddDays(-days), Width = w, Height = h, Favorite = fav, Notes = notes, Tags = tags.ToList()
    };
    private static List<ScreenshotRecord> Sample() => new()
    {
        R("alpha", "/m/Movie One.mkv", 0, 1920, 1080, true, "great sunset", "sky", "warm"),
        R("bravo", "/m/Movie Two.mp4", 3, 3840, 2160),
        R("charlie", "/m/Movie One.mkv", 10, 1280, 720, false, null, "Sky"),
        R("delta", null, 20, 640, 480),
    };
    private static List<string> Ids(IEnumerable<ScreenshotRecord> l) => l.Select(x => x.Id).ToList();
    private static List<ScreenshotRecord> Run(ScreenshotQuery q, Func<ScreenshotRecord, bool>? missing = null) => ScreenshotQueryEngine.Apply(Sample(), q, missing ?? (_ => false), Now);

    [Fact] public void AllNewestFirst() => Assert.Equal(new[] { "alpha", "bravo", "charlie", "delta" }, Ids(Run(new(null, ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
    [Fact] public void OldestFirst() => Assert.Equal(new[] { "delta", "charlie", "bravo", "alpha" }, Ids(Run(new(null, ScreenshotFilterKind.All, ScreenshotSort.Oldest, null))));
    [Fact] public void LargestImageFirst() => Assert.Equal("bravo", Run(new(null, ScreenshotFilterKind.All, ScreenshotSort.LargestImage, null))[0].Id);
    [Fact] public void AlphabeticalIgnoresCase() => Assert.Equal(new[] { "alpha", "bravo", "charlie", "delta" }, Ids(Run(new(null, ScreenshotFilterKind.All, ScreenshotSort.Alphabetical, null))));
    [Fact] public void FavoritesOnly() => Assert.Equal(new[] { "alpha" }, Ids(Run(new(null, ScreenshotFilterKind.Favorites, ScreenshotSort.Newest, null))));
    [Fact] public void RecentMeansWithinSevenDays() => Assert.Equal(new[] { "alpha", "bravo" }, Ids(Run(new(null, ScreenshotFilterKind.Recent, ScreenshotSort.Newest, null))));
    [Fact] public void MissingUsesTheCachedAnswer() => Assert.Equal(new[] { "charlie" }, Ids(Run(new(null, ScreenshotFilterKind.Missing, ScreenshotSort.Newest, null), r => r.Id == "charlie")));
    [Fact] public void CurrentMediaMatchesSourceIgnoringCase() =>
        Assert.Equal(new[] { "alpha", "charlie" }, Ids(Run(new(null, ScreenshotFilterKind.CurrentMedia, ScreenshotSort.Newest, "/m/movie one.MKV"))));
    [Fact] public void CurrentMediaWithNothingPlayingIsEmpty() => Assert.Empty(Run(new(null, ScreenshotFilterKind.CurrentMedia, ScreenshotSort.Newest, null)));
    [Fact] public void SearchFindsTitleSourceNotesAndTags()
    {
        Assert.Equal(new[] { "alpha" }, Ids(Run(new("alpha", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
        Assert.Equal(new[] { "bravo" }, Ids(Run(new("two", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
        Assert.Equal(new[] { "alpha" }, Ids(Run(new("sunset", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
        Assert.Equal(new[] { "alpha", "charlie" }, Ids(Run(new("SKY", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
        Assert.Equal(new[] { "bravo" }, Ids(Run(new("Two.mp4", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
    }
    [Fact] public void EverySearchWordMustMatch() => Assert.Equal(new[] { "alpha" }, Ids(Run(new("sky warm", ScreenshotFilterKind.All, ScreenshotSort.Newest, null))));
    [Fact] public void SearchAndFilterCombine() => Assert.Equal(new[] { "alpha" }, Ids(Run(new("sky", ScreenshotFilterKind.Favorites, ScreenshotSort.Newest, null))));
    [Fact] public void BlankSearchShowsEverything() => Assert.Equal(4, Run(new("   ", ScreenshotFilterKind.All, ScreenshotSort.Newest, null)).Count);
}

public class ScreenshotFormatTests
{
    [Fact] public void TimestampFormatsHoursMinutesSeconds() => Assert.Equal("00:45:32", ScreenshotFormat.Timestamp(2732000));
    [Fact] public void TimestampOverAnHourKeepsCounting() => Assert.Equal("100:00:00", ScreenshotFormat.Timestamp(360000000));
    [Fact] public void MissingTimestampIsUnknownNotZero() { Assert.Equal("Unknown", ScreenshotFormat.Timestamp(null)); Assert.Equal("Unknown", ScreenshotFormat.Timestamp(-5)); }
    [Fact] public void ZeroTimestampIsARealTime() => Assert.Equal("00:00:00", ScreenshotFormat.Timestamp(0));
    [Fact] public void ResolutionUsesRealPixels() { Assert.Equal("1920 × 1080", ScreenshotFormat.Resolution(1920, 1080)); Assert.Equal("Unknown", ScreenshotFormat.Resolution(0, 0)); }
    [Fact] public void FileSizeIsReadable() { Assert.Equal("512 B", ScreenshotFormat.FileSize(512)); Assert.Equal("1.5 MB", ScreenshotFormat.FileSize(1572864)); Assert.Equal("Unknown", ScreenshotFormat.FileSize(0)); }
    [Fact] public void ImportedDateIsLabelledAsImported() => Assert.StartsWith("Imported ", ScreenshotFormat.Date(new ScreenshotRecord { Imported = true, CapturedUtc = DateTime.UtcNow }));
    [Fact] public void CapturedDateIsPlain() => Assert.DoesNotContain("Imported", ScreenshotFormat.Date(new ScreenshotRecord { CapturedUtc = DateTime.UtcNow }));
    [Fact] public void TagsRoundTripAndCleanUp()
    {
        Assert.Equal(new[] { "a", "b", "c" }, ScreenshotFormat.ParseTags(" a, b ;c,, A ,").ToArray());
        Assert.Equal("a, b", ScreenshotFormat.JoinTags(new[] { "a", "b" }));
        Assert.Empty(ScreenshotFormat.ParseTags(null));
    }
}

public class ScreenshotDeletePolicyTests
{
    private static string Folder => Path.Combine(Path.GetTempPath(), "vexora_del", "Screenshots");
    private static ScreenshotRecord Rec(string path, bool imported = false) => new() { ImagePath = path, Imported = imported };

    [Fact] public void CapturedScreenshotIsAllowed() => Assert.Equal(DeleteVerdict.Allowed, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Folder, "a.png")), Folder));
    [Fact] public void CapturedScreenshotFromAnOldFolderIsStillAllowed() => Assert.Equal(DeleteVerdict.Allowed, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Path.GetTempPath(), "older", "a.png")), Folder));
    [Fact] public void ImportedByReferenceNeedsExtraConfirmation() => Assert.Equal(DeleteVerdict.NeedsExtraConfirmation, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Path.GetTempPath(), "mine", "photo.jpg"), true), Folder));
    [Fact] public void ImportedCopyInsideTheFolderIsAllowed() => Assert.Equal(DeleteVerdict.Allowed, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Folder, "copy.png"), true), Folder));
    [Fact] public void VideosAreNeverDeleted() { Assert.Equal(DeleteVerdict.Refused, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Folder, "movie.mkv")), Folder)); Assert.Equal(DeleteVerdict.Refused, ScreenshotDeletePolicy.Evaluate(Rec(Path.Combine(Folder, "song.mp3"), true), Folder)); }
    [Fact] public void RelativeAndEmptyPathsAreRefused() { Assert.False(ScreenshotDeletePolicy.IsSafeImagePath("a.png")); Assert.False(ScreenshotDeletePolicy.IsSafeImagePath("")); Assert.False(ScreenshotDeletePolicy.IsSafeImagePath(null)); Assert.False(ScreenshotDeletePolicy.IsSafeImagePath("..\\..\\a.png")); }
    [Fact] public void DriveRootAndFoldersAreRefused() { Assert.False(ScreenshotDeletePolicy.IsSafeImagePath(Path.GetPathRoot(Path.GetTempPath()))); Assert.False(ScreenshotDeletePolicy.IsSafeImagePath(Folder + Path.DirectorySeparatorChar)); }
    [Fact] public void TraversalIsResolvedBeforeTheExtensionCheck() => Assert.False(ScreenshotDeletePolicy.IsSafeImagePath(Path.Combine(Folder, "..", "..", "secret.docx")));
    [Fact] public void NullCharacterIsRefused() => Assert.False(ScreenshotDeletePolicy.IsSafeImagePath(Path.Combine(Folder, "a\0.png")));
}

public class ScreenshotImporterTests
{
    [Theory]
    [InlineData("a.png", true)] [InlineData("a.JPG", true)] [InlineData("a.jpeg", true)] [InlineData("a.bmp", true)]
    [InlineData("a.webp", false)] [InlineData("a.mkv", false)] [InlineData("a", false)]
    public void SupportedFormats(string name, bool ok) => Assert.Equal(ok, ScreenshotImporter.IsSupported(name));

    [Fact] public void ImportedRecordHasRealDataAndNoInventedTimestamp()
    {
        var now = new DateTime(2026, 12, 20, 5, 0, 0, DateTimeKind.Utc);
        var r = ScreenshotImporter.BuildRecord(Path.Combine(Path.GetTempPath(), "x.png"), 800, 600, 1234, now);
        Assert.True(r.Imported); Assert.Null(r.TimestampMs); Assert.Null(r.DurationMs); Assert.Null(r.SourcePath);
        Assert.Equal(800, r.Width); Assert.Equal(600, r.Height); Assert.Equal(1234, r.FileSize); Assert.Equal(now, r.CapturedUtc);
    }
    [Fact] public void SourceIsOnlySetWhenGiven()
    {
        var r = ScreenshotImporter.BuildRecord(Path.Combine(Path.GetTempPath(), "x.png"), 10, 10, 5, DateTime.UtcNow, Path.Combine(Path.GetTempPath(), "Movie.mkv"));
        Assert.Equal("Movie", r.SourceTitle); Assert.NotNull(r.SourcePath); Assert.Null(r.TimestampMs);
    }
}

public sealed class ScreenshotCatalogueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vexora_cat_" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static ScreenshotRecord Rec(string name) => new() { ImagePath = Path.Combine(Path.GetTempPath(), name), Width = 10, Height = 10, FileSize = 5, SourcePath = "/m/a.mkv", TimestampMs = 1000 };
    private async Task<ScreenshotStore> Open() { var s = new ScreenshotStore(_dir); await s.LoadAsync(); return s; }

    [Fact] public async Task EditingMetadataPersistsAndKeepsPixelsAndIdentity()
    {
        var s = await Open(); var r = Rec("one.png"); await s.AddAsync(r);
        var id = s.Snapshot()[0].Id; var path = s.Snapshot()[0].ImagePath;
        Assert.True(await s.UpdateAsync(id, x => { x.Title = "  Sunset  "; x.Notes = "n"; x.Tags = new() { "a", "A", "b" }; x.Favorite = true; x.Id = "hacked"; x.ImagePath = "C:\\evil.png"; }));
        var again = await Open(); var got = again.Snapshot().Single();
        Assert.Equal("Sunset", got.Title); Assert.Equal("n", got.Notes); Assert.Equal(new[] { "a", "b" }, got.Tags.ToArray()); Assert.True(got.Favorite);
        Assert.Equal(id, got.Id); Assert.Equal(path, got.ImagePath); Assert.Equal(1000, got.TimestampMs);
    }
    [Fact] public async Task UpdatingAnUnknownIdReturnsFalse() => Assert.False(await (await Open()).UpdateAsync("nope", _ => { }));
    [Fact] public async Task SnapshotCopiesCannotChangeTheStore()
    {
        var s = await Open(); await s.AddAsync(Rec("one.png"));
        s.Snapshot()[0].Title = "changed outside"; s.Snapshot()[0].Tags.Add("x");
        Assert.Null(s.Snapshot()[0].Title); Assert.Empty(s.Snapshot()[0].Tags);
    }
    [Fact] public async Task AddedRecordIsACopy()
    {
        var s = await Open(); var r = Rec("one.png"); await s.AddAsync(r); r.Title = "later";
        Assert.Null(s.Snapshot()[0].Title);
    }
    [Fact] public async Task RemoveDropsOnlyCatalogueEntries()
    {
        var s = await Open(); var file = Path.Combine(_dir, "pic.png"); Directory.CreateDirectory(_dir); await File.WriteAllBytesAsync(file, new byte[] { 1 });
        await s.AddAsync(new ScreenshotRecord { ImagePath = file, Width = 1, Height = 1, FileSize = 1 }); await s.AddAsync(Rec("two.png"));
        var id = s.Snapshot().First(x => x.ImagePath == file).Id;
        Assert.Equal(1, await s.RemoveAsync(new[] { id, "unknown" }));
        Assert.True(File.Exists(file)); Assert.Single(s.Snapshot()); Assert.False(s.ContainsImage(file));
        Assert.Equal(1, (await Open()).Snapshot().Count);
    }
    [Fact] public async Task ClearEmptiesTheCatalogueAndSurvivesRestart()
    {
        var s = await Open(); await s.AddAsync(Rec("one.png")); await s.AddAsync(Rec("two.png"));
        Assert.Equal(2, await s.ClearAsync()); Assert.Equal(0, await s.ClearAsync());
        Assert.Empty((await Open()).Snapshot());
    }
    [Fact] public async Task ChangedEventFiresForEveryKindOfChange()
    {
        var s = await Open(); int n = 0; s.Changed += () => Interlocked.Increment(ref n);
        await s.AddAsync(Rec("one.png")); var id = s.Snapshot()[0].Id;
        await s.UpdateAsync(id, x => x.Favorite = true); await s.SetCaptureFolderAsync(Path.Combine(_dir, "shots")); await s.RemoveAsync(new[] { id });
        Assert.Equal(4, n);
    }
    [Fact] public async Task CaptureFolderChoiceIsSavedAndResetsToDefault()
    {
        var s = await Open(); var f = Path.Combine(_dir, "custom"); await s.SetCaptureFolderAsync(f);
        Assert.Equal(ScreenshotPaths.Normalize(f), (await Open()).CaptureFolder);
        await s.SetCaptureFolderAsync(null);
        Assert.Equal(ScreenshotPaths.DefaultFolder(), (await Open()).CaptureFolder);
    }
    [Fact] public async Task FindAndContainsImageWork()
    {
        var s = await Open(); await s.AddAsync(Rec("one.png")); var r = s.Snapshot()[0];
        Assert.NotNull(s.Find(r.Id)); Assert.Null(s.Find("zzz")); Assert.True(s.ContainsImage(r.ImagePath)); Assert.False(s.ContainsImage(Path.Combine(_dir, "no.png")));
    }
    [Fact] public async Task ParallelEditsAndRemovesNeverLoseTheNewestState()
    {
        var s = await Open();
        for (int i = 0; i < 20; i++) await s.AddAsync(Rec($"p{i}.png"));
        var ids = s.Snapshot().Select(x => x.Id).ToList();
        var work = new List<Task>();
        foreach (var id in ids.Take(10)) work.Add(s.UpdateAsync(id, x => x.Favorite = true));
        work.Add(s.RemoveAsync(ids.Skip(15).ToList()));
        await Task.WhenAll(work);
        var again = (await Open()).Snapshot();
        Assert.Equal(15, again.Count); Assert.Equal(10, again.Count(x => x.Favorite));
    }
}
