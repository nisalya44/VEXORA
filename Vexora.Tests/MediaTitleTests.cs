using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public class MediaTitleTests
{
    [Theory]
    [InlineData("Interstellar (2014).mkv", "Interstellar", 2014)]
    [InlineData("The.Matrix.1999.1080p.BluRay.mkv", "The Matrix", 1999)]
    [InlineData("Movie Title [2023].mkv", "Movie Title", 2023)]
    [InlineData("Blade Runner 2049 (2017).mkv", "Blade Runner 2049", 2017)]
    public void Movies(string file, string title, int year)
    {
        var t = MediaTitleParser.Parse(file);
        Assert.Equal((TitleKind.Movie, title, (int?)year), (t.Kind, t.Title, t.Year));
    }

    [Theory]
    [InlineData("Show.Name.S01E02.mkv", 1, "2")]
    [InlineData("Show.Name.1x02.mkv", 1, "2")]
    [InlineData(@"D:\TV\Show Name\Season 2\S02E04.mkv", 2, "4")]
    [InlineData("Show Name S01E01-E02.mkv", 1, "1,2")]
    [InlineData("Show Name S00E01.mkv", 0, "1")]
    public void Episodes(string path, int season, string numbers)
    {
        var t = MediaTitleParser.Parse(path);
        Assert.Equal(("Show Name", season, numbers), (t.Title, t.Season, string.Join(",", t.Episodes!)));
    }

    [Theory]
    [InlineData("holiday 1920x1080.mp4")]
    [InlineData("clip 264.mp4")]
    [InlineData("2012.mkv")]
    public void Unclear_names_stay_unmatched(string file) =>
        Assert.Equal(TitleKind.Unmatched, MediaTitleParser.Parse(file).Kind);

    [Fact]
    public void Corrections_and_watched_state_survive_reload()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var store = new TitleRecordStore(file);
        store.Save(new Dictionary<string, TitleRecord>
        {
            ["a.mkv"] = new() { Watched = true, Correction = new(TitleKind.Episode, "a.mkv", "Show", Season: 1, Episodes: [1]) }
        });
        var records = store.Load();
        var series = Assert.Single(MediaShelf.Series(new[] { MediaShelf.Resolve("a.mkv", records), MediaTitleParser.Parse("Show S01E02.mkv") }));
        Assert.Equal("Show S01E02.mkv", MediaShelf.NextUnwatched(series, records)!.Path);
        File.Delete(file);
    }
}

public class TitleCorrectionTests
{
    [Fact]
    public void Mark_watched_is_saved()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        new TitleRecordStore(file).MarkWatched("a.mkv");
        Assert.True(new TitleRecordStore(file).Load()["a.mkv"].Watched);
        File.Delete(file);
    }

    [Fact]
    public void Rejects_bad_numbers_and_accepts_good_ones()
    {
        Assert.Null(TitleCorrection.Create("a.mkv", TitleKind.Episode, "Show", "", "1", "x", ""));
        Assert.Null(TitleCorrection.Create("a.mkv", TitleKind.Movie, "", "", "", "", ""));
        Assert.Equal(2014, TitleCorrection.Create("a.mkv", TitleKind.Movie, "Film", "2014", "", "", "")!.Year);
    }
}

public class TitleRuleTests
{
    [Fact]
    public void Smart_rules_see_type_series_and_watched()
    {
        var row = new LibraryRow(new LibraryItemRecord { Path = "Show S01E02.mkv", Name = "Show S01E02.mkv", IsVideo = true });
        bool Match(SmartField f, string v) => SmartRules.Matches(row, new SmartCondition(f, SmartOperator.Is, v), DateTime.UtcNow);
        Assert.True(Match(SmartField.VideoType, "TV episode"));
        Assert.True(Match(SmartField.Series, "show"));
        Assert.True(Match(SmartField.Watched, "No"));
        row.Titles = new TitleRecord { Watched = true };
        Assert.True(Match(SmartField.Watched, "Yes"));
    }
}
