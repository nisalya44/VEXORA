using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

/// <summary>Phase 7K: smart playlist rules, membership, list refreshing and storage.</summary>
public sealed class SmartPlaylistTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vexora-smart-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    public SmartPlaylistTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private LibraryRow Row(string name, bool video = true, bool fav = false, string[]? tags = null, string? title = null,
        int addedDaysAgo = 100, int? playedDaysAgo = null, long? ms = null, string? artist = null, bool missing = false) =>
        new(new LibraryItemRecord
        {
            Path = LibraryRules.Key(P("media", name)), Name = name, IsVideo = video, Favorite = fav, Tags = (tags ?? Array.Empty<string>()).ToList(),
            TitleOverride = title, AddedUtc = Now.AddDays(-addedDaysAgo), State = missing ? LibraryItemState.Missing : LibraryItemState.Present,
        },
        ms == null && artist == null ? null : new MediaSummary(ms, null, null, null, null, null, null, null, null, null, artist, null),
        playedDaysAgo == null ? null : Now.AddDays(-playedDaysAgo.Value));

    private static bool Is(LibraryRow r, SmartField f, SmartOperator op, string v = "") => SmartRules.Matches(r, new SmartCondition(f, op, v), Now);

    private static SmartPlaylist List(bool all, params SmartCondition[] c) => new() { Name = "t", MatchAll = all, Conditions = c.ToList() };

    [Fact]
    public void Each_field_is_compared_as_described()
    {
        var r = Row("Holiday.MKV", fav: true, tags: new[] { "Family" }, title: "Beach", addedDaysAgo: 3, playedDaysAgo: 10, ms: 100 * 60_000, artist: "Daft Punk");
        Assert.True(Is(r, SmartField.MediaType, SmartOperator.Is, "video"));
        Assert.False(Is(r, SmartField.MediaType, SmartOperator.Is, "Audio"));
        Assert.True(Is(r, SmartField.Format, SmartOperator.Is, ".mkv"));
        Assert.True(Is(r, SmartField.Favorite, SmartOperator.Is, "Yes"));
        Assert.True(Is(r, SmartField.Tag, SmartOperator.Is, "family"));
        Assert.False(Is(r, SmartField.Tag, SmartOperator.IsNot, "family"));
        Assert.True(Is(r, SmartField.Title, SmartOperator.Contains, "beach"));
        Assert.True(Is(r, SmartField.Title, SmartOperator.Contains, "holiday"));
        Assert.True(Is(r, SmartField.Path, SmartOperator.Contains, "media"));
        Assert.True(Is(r, SmartField.DateAdded, SmartOperator.InLastDays, "7"));
        Assert.False(Is(r, SmartField.DateAdded, SmartOperator.InLastDays, "2"));
        Assert.True(Is(r, SmartField.LastPlayed, SmartOperator.NotInLastDays, "7"));
        Assert.False(Is(r, SmartField.LastPlayed, SmartOperator.Never));
        Assert.True(Is(r, SmartField.Duration, SmartOperator.GreaterThan, "90"));
        Assert.False(Is(r, SmartField.Duration, SmartOperator.LessThan, "90"));
        Assert.True(Is(r, SmartField.Artist, SmartOperator.Is, "daft punk"));
        Assert.True(Is(r, SmartField.FileState, SmartOperator.Is, "Present"));
        Assert.True(Is(Row("x.mp4", missing: true), SmartField.FileState, SmartOperator.Is, "Missing"));
    }

    [Fact]
    public void Unknown_metadata_is_never_guessed()
    {
        var r = Row("a.mp3", video: false);
        Assert.False(Is(r, SmartField.Duration, SmartOperator.LessThan, "90"));
        Assert.False(Is(r, SmartField.Artist, SmartOperator.NotContains, "x"));
        Assert.False(Is(r, SmartField.Album, SmartOperator.IsNot, "x"));
        Assert.True(Is(r, SmartField.Duration, SmartOperator.IsUnknown));
        Assert.True(Is(r, SmartField.Artist, SmartOperator.IsUnknown));
        Assert.True(Is(r, SmartField.LastPlayed, SmartOperator.Never));
    }

    [Fact]
    public void All_any_empty_and_invalid_rules()
    {
        var r = Row("a.mp4", fav: true);
        var video = new SmartCondition(SmartField.MediaType, SmartOperator.Is, "Video");
        var mp3 = new SmartCondition(SmartField.Format, SmartOperator.Is, "mp3");
        var bad = new SmartCondition(SmartField.DateAdded, SmartOperator.InLastDays, "soon");
        Assert.False(SmartRules.Matches(r, List(true, video, mp3), Now));
        Assert.True(SmartRules.Matches(r, List(false, video, mp3), Now));
        Assert.False(SmartRules.Matches(r, List(true), Now));
        Assert.False(SmartRules.Matches(r, List(true, video, bad), Now));
        Assert.NotNull(SmartRules.Validate(List(true)));
        Assert.NotNull(SmartRules.Validate(List(true, bad)));
        Assert.NotNull(SmartRules.Validate(List(true, new SmartCondition(SmartField.Favorite, SmartOperator.Contains, "Yes"))));
        Assert.Null(SmartRules.Validate(List(true, video)));
    }

    [Fact]
    public void Membership_follows_the_rows_in_a_stable_order()
    {
        var p = List(true, new SmartCondition(SmartField.Favorite, SmartOperator.Is, "Yes"));
        var rows = new List<LibraryRow> { Row("b.mp4", fav: true), Row("c.mp4") };
        List<string> Names() => SmartRules.Evaluate(p, rows, Now).Select(r => r.FileName).ToList();
        Assert.Equal(new[] { "b.mp4" }, Names());
        rows.Add(Row("a.mp4", fav: true));
        Assert.Equal(new[] { "a.mp4", "b.mp4" }, Names());
        rows.RemoveAll(r => r.FileName == "b.mp4");
        Assert.Equal(new[] { "a.mp4" }, Names());
    }

    [Fact]
    public void Refreshing_keeps_order_and_the_playing_file()
    {
        var next = SmartRules.Refresh(new[] { "c", "a", "b" }, new[] { "d", "b", "c" }, "A");
        Assert.Equal(new[] { "c", "a", "b", "d" }, next);
        Assert.Equal(new[] { "c", "b", "d" }, SmartRules.Refresh(next, new[] { "d", "b", "c" }, "c"));
        Assert.Equal(new[] { "b" }, SmartRules.Refresh(new[] { "b" }, new[] { "b" }, "not-listed"));
    }

    [Fact]
    public async Task Definitions_survive_a_restart_and_leave_playlists_alone()
    {
        string manual = P("playlists.json");
        File.WriteAllText(manual, "untouched");
        var store = new SmartPlaylistStore(_root);
        var a = List(false, new SmartCondition(SmartField.Tag, SmartOperator.Is, "x")); a.Name = "A"; a.Sort = LibrarySort.DateAdded;
        var copy = a.Duplicate("B");
        Assert.True(await store.SaveAsync(new[] { a, copy }));
        var loaded = await new SmartPlaylistStore(_root).LoadAsync();
        Assert.Equal(new[] { "A", "B" }, loaded.Select(p => p.Name).ToList());
        Assert.False(loaded[0].MatchAll);
        Assert.Equal(LibrarySort.DateAdded, loaded[0].Sort);
        Assert.NotEqual(loaded[0].Id, loaded[1].Id);
        loaded[0].Name = "Renamed";
        await store.SaveAsync(new[] { loaded[0] });
        Assert.Equal("Renamed", (await store.LoadAsync()).Single().Name);
        Assert.Equal("untouched", File.ReadAllText(manual));
    }

    [Fact]
    public async Task Damaged_and_unknown_content_is_handled_safely()
    {
        string file = P(SmartPlaylistStore.FileName);
        Assert.Empty(await new SmartPlaylistStore(_root).LoadAsync());
        File.WriteAllText(file, "{\"Version\":1,\"Items\":[5,{\"Name\":\"ok\",\"Conditions\":[{\"Field\":\"Mood\",\"Operator\":\"Is\",\"Value\":null},null]}]}");
        var p = (await new SmartPlaylistStore(_root).LoadAsync()).Single();
        Assert.Equal(SmartField.Unknown, p.Conditions.Single().Field);
        Assert.False(SmartRules.Matches(Row("a.mp4"), p, Now));
        Assert.True(File.Exists(file + ".corrupt"));
        File.WriteAllText(file, "not json");
        Assert.Empty(await new SmartPlaylistStore(_root).LoadAsync());
    }

    [Fact]
    public async Task Catalog_changes_and_history_reach_the_results()
    {
        var store = new JsonLibraryItemStore(P("data"));
        var indexer = new LibraryIndexer(new MediaScanner(), store);
        string lib = Directory.CreateDirectory(P("lib")).FullName, file = Path.Combine(lib, "a.mp4");
        var fav = List(true, new SmartCondition(SmartField.Favorite, SmartOperator.Is, "Yes"));
        var played = List(true, new SmartCondition(SmartField.LastPlayed, SmartOperator.InLastDays, "7"));
        var recent = new List<RecentEntry>();
        async Task<List<LibraryRow>> Rows() => LibraryViewBuilder.BuildRows(await store.LoadVisibleAsync(), null, LibraryViewBuilder.PlayedFrom(recent));
        Task Scan() => indexer.RescanAsync(new[] { lib }, new ScanOptions(), true, null, CancellationToken.None);

        File.WriteAllText(file, "x");
        await Scan();
        Assert.Empty(SmartRules.Evaluate(fav, await Rows(), DateTime.UtcNow));
        await store.UpdateAsync(c => c.SetFavorite(new[] { file }, true));
        recent.Add(new RecentEntry { Path = file, LastOpened = DateTime.Now });
        Assert.Single(SmartRules.Evaluate(fav, await Rows(), DateTime.UtcNow));
        Assert.Single(SmartRules.Evaluate(played, await Rows(), DateTime.UtcNow));
        await store.UpdateAsync(c => c.Exclude(new[] { file }));
        Assert.Empty(SmartRules.Evaluate(fav, await Rows(), DateTime.UtcNow));
    }
}
