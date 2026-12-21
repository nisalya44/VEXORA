using System.Text.Json;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

/// <summary>Phase 4A: library catalog, query engine, persistence, metadata cache and rescans.</summary>
public sealed class LibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vexora-lib-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    public LibraryTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private static LibraryItemRecord Rec(string path, bool video = true, long size = 100, DateTime? added = null, DateTime? modified = null,
        bool fav = false, string[]? tags = null, string? title = null, LibraryItemState state = LibraryItemState.Present) => new()
    {
        Path = LibraryRules.Key(path), Name = Path.GetFileName(path), IsVideo = video, Size = size, AddedUtc = added ?? Now.AddDays(-100), ModifiedUtc = modified,
        Favorite = fav, Tags = (tags ?? Array.Empty<string>()).ToList(), TitleOverride = title, State = state,
    };

    private static LibraryRow Row(LibraryItemRecord r, MediaSummary? s = null, DateTime? played = null) => new(r, s, played);

    private static MediaSummary Dur(long ms, string? artist = null, string? album = null) => new(ms, null, null, null, null, null, null, null, null, null, artist, album);

    // ------------------------------------------------------------------ search

    [Fact]
    public void Search_matches_name_path_format_title_and_tags()
    {
        var movie = Row(Rec(P("Films", "Inception.mkv"), tags: new[] { "scifi", "nolan" }));
        var song = Row(Rec(P("Music", "Track01.flac"), video: false, title: "Moonlight"));
        var rows = new[] { movie, song };
        List<string> Find(string q) => LibraryQueryEngine.Filter(rows, new LibraryQuery(q)).Select(r => r.FileName).ToList();

        Assert.Equal(new[] { "Inception.mkv" }, Find("incept"));            // file name, case-insensitive
        Assert.Equal(new[] { "Track01.flac" }, Find("music"));              // folder in the full path
        Assert.Equal(new[] { "Track01.flac" }, Find("flac"));               // extension
        Assert.Equal(new[] { "Track01.flac" }, Find("moonlight"));          // display-title override
        Assert.Equal(new[] { "Inception.mkv" }, Find("NOLAN"));             // user tag
        Assert.Equal(2, Find("").Count);
        Assert.Empty(Find("zzz"));
    }

    [Fact]
    public void Search_matches_artist_and_album_when_known_and_needs_every_word()
    {
        var a = Row(Rec(P("a.mp3"), video: false), Dur(1000, "Daft Punk", "Discovery"));
        var b = Row(Rec(P("b.mp3"), video: false));                            // nothing known about this one
        var rows = new[] { a, b };
        Assert.Equal(new[] { "a.mp3" }, LibraryQueryEngine.Filter(rows, new LibraryQuery("daft discovery")).Select(r => r.FileName));
        Assert.Empty(LibraryQueryEngine.Filter(rows, new LibraryQuery("daft thriller")));   // all words must match
    }

    [Fact]
    public void Search_never_matches_across_two_fields()
    {
        var r = Row(Rec(P("ab.mp4"), tags: new[] { "cd" }));
        Assert.Empty(LibraryQueryEngine.Filter(new[] { r }, new LibraryQuery("mp4cd")));
    }

    // ------------------------------------------------------------------ filters

    [Fact]
    public void Filters_combine_with_search_format_and_each_other()
    {
        var rows = new[]
        {
            Row(Rec(P("a.mp4"), fav: true, tags: new[] { "trip" })),
            Row(Rec(P("b.mkv"), fav: true, tags: new[] { "trip" })),
            Row(Rec(P("c.mp4"), tags: new[] { "trip" })),
            Row(Rec(P("d.mp3"), video: false, fav: true, tags: new[] { "trip" })),
        };
        List<string> Run(LibraryQuery q) => LibraryQueryEngine.Filter(rows, q).Select(r => r.FileName).OrderBy(x => x).ToList();

        Assert.Equal(new[] { "a.mp4", "b.mkv", "d.mp3" }, Run(new LibraryQuery("trip", LibraryScope.Favorites)));
        Assert.Equal(new[] { "a.mp4" }, Run(new LibraryQuery("trip", LibraryScope.Favorites, "MP4")));
        Assert.Equal(new[] { "a.mp4", "c.mp4" }, Run(new LibraryQuery("", LibraryScope.Video, "mp4")));
        Assert.Equal(new[] { "d.mp3" }, Run(new LibraryQuery("trip", LibraryScope.Audio)));
        Assert.Empty(Run(new LibraryQuery("trip", LibraryScope.Audio, "MP4")));
    }

    [Fact]
    public void Favorites_scope_shows_only_favorites()
    {
        var rows = new[] { Row(Rec(P("a.mp4"), fav: true)), Row(Rec(P("b.mp4"))) };
        Assert.Equal(new[] { "a.mp4" }, LibraryQueryEngine.Filter(rows, new LibraryQuery(Scope: LibraryScope.Favorites)).Select(r => r.FileName));
        Assert.Equal(1, LibraryQueryEngine.Count(rows).Favorites);
    }

    [Fact]
    public void Recently_added_uses_the_added_date_and_a_fixed_window()
    {
        var rows = new[]
        {
            Row(Rec(P("new.mp4"), added: Now.AddDays(-1))),
            Row(Rec(P("edge.mp4"), added: Now.AddDays(-LibraryQueryEngine.RecentlyAddedDays + 1))),
            Row(Rec(P("old.mp4"), added: Now.AddDays(-LibraryQueryEngine.RecentlyAddedDays - 1))),
        };
        var found = LibraryQueryEngine.Filter(rows, new LibraryQuery(Scope: LibraryScope.RecentlyAdded, NowUtc: Now)).Select(r => r.FileName).OrderBy(x => x);
        Assert.Equal(new[] { "edge.mp4", "new.mp4" }, found);
    }

    [Fact]
    public void Recently_played_needs_a_play_date_and_sorts_newest_first()
    {
        var rows = new[]
        {
            Row(Rec(P("never.mp4"))),
            Row(Rec(P("old.mp4")), played: Now.AddDays(-5)),
            Row(Rec(P("latest.mp4")), played: Now.AddHours(-1)),
        };
        var q = new LibraryQuery(Scope: LibraryScope.RecentlyPlayed, Sort: LibrarySort.LastPlayed, NowUtc: Now);
        Assert.Equal(new[] { "latest.mp4", "old.mp4" }, LibraryQueryEngine.Flatten(LibraryQueryEngine.Run(rows, q)).Select(r => r.FileName));
    }

    // ------------------------------------------------------------------ sorting and grouping

    [Fact]
    public void Sorting_orders_each_column_and_keeps_unknown_values_last()
    {
        var rows = new[]
        {
            Row(Rec(P("b.mp4"), size: 50, modified: Now.AddDays(-3), added: Now.AddDays(-9)), Dur(60_000)),
            Row(Rec(P("a.mp3"), video: false, size: 900, modified: Now.AddDays(-1), added: Now.AddDays(-2)), Dur(5_000)),
            Row(Rec(P("c.mkv"), size: 400, modified: null, added: Now.AddDays(-5))),                 // duration and modified date unknown
        };
        List<string> By(LibrarySort s) => LibraryQueryEngine.Sort(rows, s).Select(r => r.FileName).ToList();

        Assert.Equal(new[] { "a.mp3", "b.mp4", "c.mkv" }, By(LibrarySort.NameAsc));
        Assert.Equal(new[] { "c.mkv", "b.mp4", "a.mp3" }, By(LibrarySort.NameDesc));
        Assert.Equal(new[] { "a.mp3", "c.mkv", "b.mp4" }, By(LibrarySort.Size));            // largest first
        Assert.Equal(new[] { "a.mp3", "b.mp4", "c.mkv" }, By(LibrarySort.Modified));       // newest first, unknown last
        Assert.Equal(new[] { "a.mp3", "c.mkv", "b.mp4" }, By(LibrarySort.DateAdded));
        Assert.Equal(new[] { "b.mp4", "a.mp3", "c.mkv" }, By(LibrarySort.Duration));       // longest first, unknown last (never invented)
        Assert.Equal(new[] { "b.mp4", "c.mkv", "a.mp3" }, By(LibrarySort.Type));           // video before audio
    }

    [Fact]
    public void Name_sort_follows_the_display_title_override()
    {
        var rows = new[] { Row(Rec(P("a.mp4"), title: "Zebra")), Row(Rec(P("m.mp4"))) };
        Assert.Equal(new[] { "m.mp4", "a.mp4" }, LibraryQueryEngine.Sort(rows, LibrarySort.NameAsc).Select(r => r.FileName));
    }

    [Fact]
    public void Grouping_by_folder_type_and_format_keeps_the_sort_inside_groups()
    {
        var rows = new[]
        {
            Row(Rec(P("Movies", "b.mp4"))), Row(Rec(P("Movies", "a.mkv"))), Row(Rec(P("Music", "z.mp3"), video: false)), Row(Rec(P("Music", "y.flac"), video: false)),
        };
        var byFolder = LibraryQueryEngine.Run(rows, new LibraryQuery(Grouping: LibraryGrouping.Folder));
        Assert.Equal(2, byFolder.Count);
        Assert.Equal(P("Movies"), byFolder[0].Header);
        Assert.Equal(new[] { "a.mkv", "b.mp4" }, byFolder[0].Rows.Select(r => r.FileName));

        var byType = LibraryQueryEngine.Run(rows, new LibraryQuery(Grouping: LibraryGrouping.Type));
        Assert.Equal(new[] { "Video", "Audio" }, byType.Select(g => g.Header));

        var byFormat = LibraryQueryEngine.Run(rows, new LibraryQuery(Grouping: LibraryGrouping.Format));
        Assert.Equal(new[] { "FLAC", "MKV", "MP3", "MP4" }, byFormat.Select(g => g.Header));

        var none = LibraryQueryEngine.Run(rows, new LibraryQuery());
        Assert.Single(none);
        Assert.Null(none[0].Header);
    }

    [Fact]
    public void Formats_lists_each_format_once()
    {
        var rows = new[] { Row(Rec(P("a.MP4"))), Row(Rec(P("b.mp4"))), Row(Rec(P("c.flac"), video: false)) };
        Assert.Equal(new[] { "FLAC", "MP4" }, LibraryQueryEngine.Formats(rows));
    }

    // ------------------------------------------------------------------ paths and tags

    [Fact]
    public void Different_spellings_of_one_path_are_one_item()
    {
        string a = P("Movies", "x.mp4");
        string b = P("Movies", "sub", "..", "X.MP4");
        Assert.Equal(LibraryRules.Key(a).ToUpperInvariant(), LibraryRules.Key(b).ToUpperInvariant());

        var cat = new LibraryCatalog();
        cat.LoadUser(new[] { new LibraryUserEntry { Path = a, Favorite = true }, new LibraryUserEntry { Path = b, Tags = new() { "x" } } });
        Assert.Equal(1, cat.Count);
        var r = cat.Snapshot(false).Single();
        Assert.True(r.Favorite);
        Assert.Equal(new[] { "x" }, r.Tags);

        var scanned = new[] { new LibraryItem(a, "x.mp4", true, 1), new LibraryItem(b, "X.MP4", true, 1) };
        var merge = cat.Merge(scanned, new LibraryMergePolicy(new[] { P("Movies") }, true, false), Now, _ => true);
        Assert.Equal(1, merge.Visible);
        Assert.Equal(1, cat.Count);
    }

    [Fact]
    public void Tags_are_cleaned_deduplicated_and_limited()
    {
        Assert.Equal(new[] { "Action", "2020" }, LibraryRules.ParseTags(" Action, action ;2020,, \t"));
        Assert.Equal(LibraryRules.MaxTags, LibraryRules.CleanTags(Enumerable.Range(0, 50).Select(i => "t" + i)).Count);
        Assert.Equal(LibraryRules.MaxTagLength, LibraryRules.CleanTags(new[] { new string('x', 200) }).Single().Length);
        Assert.Null(LibraryRules.CleanTitle("   "));
    }

    // ------------------------------------------------------------------ merge, rescans, missing files

    private static LibraryMergePolicy Policy(string folder, bool recursive = true, bool hide = false, string[]? unreachable = null) =>
        new(new[] { folder }, recursive, hide, unreachable);

    [Fact]
    public void User_data_survives_rescans_and_added_date_is_kept()
    {
        string f = P("Lib", "a.mp4");
        var cat = new LibraryCatalog();
        var item = new LibraryItem(f, "a.mp4", true, 10, Now);
        cat.Merge(new[] { item }, Policy(P("Lib")), Now.AddDays(-30), _ => true);
        cat.SetFavorite(new[] { f }, true); cat.SetTags(f, new[] { "keep" }); cat.SetTitle(f, "My title");

        var later = cat.Merge(new[] { item with { Size = 20 } }, Policy(P("Lib")), Now, _ => true);
        var r = cat.Get(f)!;
        Assert.Equal(1, later.Updated);
        Assert.True(r.Favorite);
        Assert.Equal(new[] { "keep" }, r.Tags);
        Assert.Equal("My title", r.TitleOverride);
        Assert.Equal(Now.AddDays(-30), r.AddedUtc);          // added date is not reset by a rescan
        Assert.Equal(20, r.Size);
    }

    [Fact]
    public void A_file_that_disappears_is_missing_not_deleted_and_returns_when_it_comes_back()
    {
        string f = P("Lib", "gone.mp4");
        var cat = new LibraryCatalog();
        var item = new LibraryItem(f, "gone.mp4", true, 10, Now);
        cat.Merge(new[] { item }, Policy(P("Lib")), Now, _ => true);
        cat.SetFavorite(new[] { f }, true);

        var m = cat.Merge(Array.Empty<LibraryItem>(), Policy(P("Lib")), Now, _ => false);
        Assert.Equal(1, m.Missing);
        var r = cat.Get(f)!;
        Assert.Equal(LibraryItemState.Missing, r.State);
        Assert.True(r.IsVisible);
        Assert.True(r.Favorite);
        Assert.True(Row(r).IsMissing);
        Assert.Single(LibraryQueryEngine.Filter(new[] { Row(r) }, new LibraryQuery(Scope: LibraryScope.Missing)));

        cat.Merge(new[] { item }, Policy(P("Lib")), Now, _ => true);
        Assert.Equal(LibraryItemState.Present, cat.Get(f)!.State);
        Assert.True(cat.Get(f)!.Favorite);
    }

    [Fact]
    public void Hide_missing_policy_hides_but_keeps_user_data()
    {
        string f = P("Lib", "gone.mp4");
        var cat = new LibraryCatalog();
        cat.Merge(new[] { new LibraryItem(f, "gone.mp4", true, 10) }, Policy(P("Lib")), Now, _ => true);
        cat.SetTags(f, new[] { "x" });
        var m = cat.Merge(Array.Empty<LibraryItem>(), Policy(P("Lib"), hide: true), Now, _ => false);
        Assert.Equal(0, m.Visible);
        Assert.Equal(new[] { "x" }, cat.Get(f)!.Tags);                      // still there, just not shown
    }

    [Fact]
    public void Files_under_an_unreachable_folder_stay_visible_as_missing_even_when_missing_files_are_hidden()
    {
        string f = P("Usb", "a.mp4");
        var cat = new LibraryCatalog();
        cat.Merge(new[] { new LibraryItem(f, "a.mp4", true, 10) }, Policy(P("Usb")), Now, _ => true);
        var m = cat.Merge(Array.Empty<LibraryItem>(), Policy(P("Usb"), hide: true, unreachable: new[] { P("Usb") }), Now, _ => false);
        Assert.Equal(1, m.Visible);
        Assert.Equal(LibraryItemState.Missing, cat.Get(f)!.State);
    }

    [Fact]
    public void Removing_a_folder_hides_its_files_but_keeps_user_data_and_drops_the_rest()
    {
        string a = P("A", "a.mp4"), b = P("A", "b.mp4");
        var cat = new LibraryCatalog();
        cat.Merge(new[] { new LibraryItem(a, "a.mp4", true, 1), new LibraryItem(b, "b.mp4", true, 1) }, Policy(P("A")), Now, _ => true);
        cat.SetFavorite(new[] { a }, true);
        var m = cat.Merge(Array.Empty<LibraryItem>(), new LibraryMergePolicy(Array.Empty<string>(), true, false), Now, _ => true);
        Assert.Equal(0, m.Visible);
        Assert.Equal(1, cat.Count);                                          // only the favorite is remembered
        Assert.True(cat.Get(a)!.Favorite);
        Assert.Null(cat.Get(b));
    }

    [Fact]
    public void Turning_off_subfolders_or_formats_hides_files_that_still_exist_instead_of_calling_them_missing()
    {
        string f = P("Lib", "Sub", "a.mp4");
        var cat = new LibraryCatalog();
        cat.Merge(new[] { new LibraryItem(f, "a.mp4", true, 1) }, Policy(P("Lib")), Now, _ => true);
        var m = cat.Merge(Array.Empty<LibraryItem>(), Policy(P("Lib"), recursive: false), Now, _ => true);
        Assert.Equal(0, m.Visible);
        Assert.Equal(0, m.Missing);

        // still inside the folder, still on disk, but excluded by scan rules (for example extended formats switched off)
        string g = P("Lib", "b.ts");
        cat.Merge(new[] { new LibraryItem(g, "b.ts", true, 1) }, Policy(P("Lib")), Now, _ => true);
        var m2 = cat.Merge(Array.Empty<LibraryItem>(), Policy(P("Lib")), Now, _ => true);
        Assert.Equal(0, m2.Missing);
    }

    [Fact]
    public void Remove_from_library_keeps_the_file_and_the_user_data_and_can_be_undone()
    {
        string f = P("Lib", "a.mp4");
        var item = new LibraryItem(f, "a.mp4", true, 1);
        var cat = new LibraryCatalog();
        cat.Merge(new[] { item }, Policy(P("Lib")), Now, _ => true);
        cat.SetFavorite(new[] { f }, true);
        Assert.Equal(1, cat.Exclude(new[] { f }));
        Assert.Empty(cat.Snapshot(true));
        cat.Merge(new[] { item }, Policy(P("Lib")), Now, _ => true);          // a rescan does not bring it back
        Assert.Empty(cat.Snapshot(true));
        Assert.Equal(1, cat.RestoreExcluded());
        Assert.True(Assert.Single(cat.Snapshot(true)).Favorite);
    }

    [Fact]
    public void Bulk_tag_changes_keep_other_tags()
    {
        string a = P("a.mp4"), b = P("b.mp4");
        var cat = new LibraryCatalog();
        cat.Merge(new[] { new LibraryItem(a, "a.mp4", true, 1), new LibraryItem(b, "b.mp4", true, 1) }, Policy(_root), Now, _ => true);
        cat.SetTags(a, new[] { "old", "keep" });
        cat.ChangeTags(new[] { a, b }, new[] { "new" }, new[] { "OLD" });
        Assert.Equal(new[] { "keep", "new" }, cat.Get(a)!.Tags);
        Assert.Equal(new[] { "new" }, cat.Get(b)!.Tags);
    }

    // ------------------------------------------------------------------ persistence

    [Fact]
    public async Task Library_data_persists_across_store_instances()
    {
        string f = P("Lib", "a.mp4");
        var s1 = new JsonLibraryItemStore(P("data"));
        await s1.UpdateAsync(c =>
        {
            c.Merge(new[] { new LibraryItem(f, "a.mp4", true, 42, Now) }, Policy(P("Lib")), Now, _ => true);
            c.SetFavorite(new[] { f }, true); c.SetTags(f, new[] { "one", "two" }); c.SetTitle(f, "Nice");
            return 0;
        });

        var s2 = new JsonLibraryItemStore(P("data"));
        var r = Assert.Single(await s2.LoadVisibleAsync());
        Assert.True(r.Favorite);
        Assert.Equal(new[] { "one", "two" }, r.Tags);
        Assert.Equal("Nice", r.TitleOverride);
        Assert.Equal(42, r.Size);
        Assert.Equal(Now, r.AddedUtc);
        Assert.True(File.Exists(P("data", JsonLibraryItemStore.UserFile)));
        Assert.False(File.Exists(P("data", "settings.json")));              // nothing about the library goes into settings.json
    }

    [Fact]
    public async Task Toggling_a_favorite_only_rewrites_the_small_user_file()
    {
        string f = P("Lib", "a.mp4");
        var s = new JsonLibraryItemStore(P("data"));
        await s.UpdateAsync(c => { c.Merge(new[] { new LibraryItem(f, "a.mp4", true, 1) }, Policy(P("Lib")), Now, _ => true); return 0; });
        var indexStamp = File.GetLastWriteTimeUtc(s.IndexPath);
        await Task.Delay(30);
        await s.UpdateAsync(c => c.SetFavorite(new[] { f }, true));
        Assert.Equal(indexStamp, File.GetLastWriteTimeUtc(s.IndexPath));
    }

    [Fact]
    public async Task A_damaged_main_file_falls_back_to_the_backup()
    {
        string f = P("Lib", "a.mp4");
        var s1 = new JsonLibraryItemStore(P("data"));
        await s1.UpdateAsync(c => { c.Merge(new[] { new LibraryItem(f, "a.mp4", true, 1) }, Policy(P("Lib")), Now, _ => true); c.SetFavorite(new[] { f }, true); return 0; });
        await s1.UpdateAsync(c => c.SetTags(f, new[] { "second" }));        // second save creates the .bak of the first good file
        File.WriteAllText(s1.UserPath, "{ this is not json");

        var s2 = new JsonLibraryItemStore(P("data"));
        var r = Assert.Single(await s2.LoadVisibleAsync());
        Assert.True(r.Favorite);                                             // restored from the last good copy
        Assert.True(File.Exists(s1.UserPath + ".corrupt"));                  // the damaged file was kept aside, not lost

        await s2.UpdateAsync(c => c.SetTags(f, new[] { "after" }));          // saving again repairs the main file
        Assert.True(SafeJsonOk(s1.UserPath));
    }

    private static bool SafeJsonOk(string path) { try { using var d = JsonDocument.Parse(File.ReadAllText(path)); return true; } catch { return false; } }

    [Fact]
    public async Task Garbage_files_and_garbage_entries_never_crash_and_good_entries_survive()
    {
        Directory.CreateDirectory(P("data"));
        string good = LibraryRules.Key(P("Lib", "ok.mp4"));
        string json = "{\"Version\":1,\"Items\":[ 17, {\"Path\":" + JsonSerializer.Serialize(good) + ",\"Favorite\":true}, {\"Path\":5,\"Favorite\":\"maybe\"}, null ]}";
        File.WriteAllText(P("data", JsonLibraryItemStore.UserFile), json);
        File.WriteAllText(P("data", JsonLibraryItemStore.IndexFile), "\0\0\0 not json at all");

        var s = new JsonLibraryItemStore(P("data"));
        var cat = await s.UpdateAsync(c => c.Snapshot(false));
        Assert.True(Assert.Single(cat).Favorite);
        Assert.True(s.SkippedEntries >= 2);
    }

    [Fact]
    public async Task Missing_files_on_disk_start_an_empty_library()
    {
        var s = new JsonLibraryItemStore(P("nothing-here"));
        Assert.Empty(await s.LoadVisibleAsync());
    }

    [Fact]
    public async Task Concurrent_updates_are_all_kept()
    {
        var s = new JsonLibraryItemStore(P("data"));
        var paths = Enumerable.Range(0, 60).Select(i => P("Lib", $"f{i}.mp4")).ToList();
        await s.UpdateAsync(c => { c.Merge(paths.Select(p => new LibraryItem(p, Path.GetFileName(p), true, 1)), Policy(P("Lib")), Now, _ => true); return 0; });

        await Task.WhenAll(paths.Select((p, i) => Task.Run(() => s.UpdateAsync(c =>
        {
            c.SetFavorite(new[] { p }, true);
            c.SetTags(p, new[] { "t" + i });
            return 0;
        }))));

        var again = new JsonLibraryItemStore(P("data"));
        var all = await again.LoadVisibleAsync();
        Assert.Equal(60, all.Count);
        Assert.True(all.All(r => r.Favorite && r.Tags.Count == 1));
    }

    // ------------------------------------------------------------------ scanner and cancellation

    private sealed class FakeScanner : IMediaScanner
    {
        public Func<CancellationToken, ScanReport> Result = _ => new ScanReport(new List<LibraryItem>(), Array.Empty<string>());
        public Task<List<LibraryItem>> ScanAsync(IEnumerable<string> folders, IProgress<int>? progress, CancellationToken ct, ScanOptions? options = null) =>
            Task.FromResult(Result(ct).Items);
        public Task<ScanReport> ScanDetailedAsync(IEnumerable<string> folders, IProgress<ScanProgress>? progress, CancellationToken ct, ScanOptions? options = null) =>
            Task.FromResult(Result(ct));
    }

    [Fact]
    public async Task A_cancelled_scan_keeps_the_last_successful_library()
    {
        string a = P("Lib", "a.mp4"), b = P("Lib", "b.mp4");
        var store = new JsonLibraryItemStore(P("data"));
        var scanner = new FakeScanner { Result = _ => new ScanReport(new List<LibraryItem> { new(a, "a.mp4", true, 1), new(b, "b.mp4", true, 1) }, Array.Empty<string>()) };
        var indexer = new LibraryIndexer(scanner, store, () => Now);
        var first = await indexer.RescanAsync(new[] { P("Lib") }, new ScanOptions(), false, null, CancellationToken.None);
        Assert.Equal(2, first.Records.Count);

        using var cts = new CancellationTokenSource();
        scanner.Result = ct => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return new ScanReport(new List<LibraryItem>(), Array.Empty<string>()); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => indexer.RescanAsync(new[] { P("Lib") }, new ScanOptions(), false, null, cts.Token));

        Assert.Equal(2, (await store.LoadVisibleAsync()).Count);              // nothing was removed or flagged missing

        // even if the scanner finished just as the user pressed Cancel, nothing is merged
        using var cts2 = new CancellationTokenSource();
        scanner.Result = _ => { cts2.Cancel(); return new ScanReport(new List<LibraryItem>(), Array.Empty<string>()); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => indexer.RescanAsync(new[] { P("Lib") }, new ScanOptions(), false, null, cts2.Token));
        Assert.Equal(2, (await store.LoadVisibleAsync()).Count);
    }

    [Fact]
    public async Task The_real_scanner_lists_each_file_once_reports_bad_folders_and_never_changes_files()
    {
        Directory.CreateDirectory(P("Lib", "Sub"));
        string a = P("Lib", "a.mp4"), b = P("Lib", "Sub", "b.mp3"), c = P("Lib", "notes.txt");
        File.WriteAllText(a, "x"); File.WriteAllText(b, "yy"); File.WriteAllText(c, "z");
        var before = new[] { a, b, c }.ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), new FileInfo(p).Length));

        var report = await new MediaScanner().ScanDetailedAsync(new[] { P("Lib"), P("Lib", "Sub"), P("Lib", "..", "Lib"), P("DoesNotExist") }, null, CancellationToken.None);
        Assert.Equal(2, report.Items.Count);                                  // overlapping folders and spellings: no duplicates
        Assert.Equal(new[] { LibraryRules.Key(P("DoesNotExist")) }, report.SkippedFolders.ToList());
        Assert.True(report.Items.All(i => i.ModifiedUtc != null));
        foreach (var kv in before) Assert.Equal(kv.Value, (File.GetLastWriteTimeUtc(kv.Key), new FileInfo(kv.Key).Length));

        var noSub = await new MediaScanner().ScanDetailedAsync(new[] { P("Lib") }, null, CancellationToken.None, new ScanOptions(IncludeSubfolders: false));
        Assert.Equal(new[] { "a.mp4" }, noSub.Items.Select(i => i.Name));

        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MediaScanner().ScanDetailedAsync(new[] { P("Lib") }, null, cts.Token));
    }

    // ------------------------------------------------------------------ metadata cache

    [Fact]
    public void Cached_metadata_is_dropped_when_the_file_changes()
    {
        var cache = new MediaSummaryCache();
        string f = P("a.mp4");
        var fp = new FileFingerprint(100, 5000);
        cache.Put(f, fp, Dur(1234));
        Assert.True(cache.TryGet(f, fp, out var s));
        Assert.Equal(1234L, s.DurationMs);

        Assert.False(cache.TryGet(f, new FileFingerprint(100, 5001), out _));      // modified time changed
        Assert.False(cache.TryGet(f, fp, out _));                                   // the stale entry is gone for good
        Assert.Equal(0, cache.Count);

        cache.Put(f, fp, Dur(1));
        Assert.False(cache.TryGet(f, new FileFingerprint(101, 5000), out _));       // size changed
    }

    [Fact]
    public void Cache_peek_uses_the_scan_facts_and_ignores_stale_entries()
    {
        var cache = new MediaSummaryCache();
        var rec = Rec(P("a.mp4"), size: 100, modified: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        cache.Put(rec.Path, new FileFingerprint(100, rec.ModifiedUtc!.Value.Ticks), Dur(500));
        Assert.Equal(500L, cache.Peek(rec)!.DurationMs);
        rec.Size = 101;
        Assert.Null(cache.Peek(rec));
    }

    [Fact]
    public void Cache_is_bounded_and_round_trips()
    {
        var cache = new MediaSummaryCache(3);
        for (int i = 0; i < 6; i++) cache.Put(P($"f{i}.mp4"), new FileFingerprint(i, i), Dur(i + 1));
        Assert.Equal(3, cache.Count);
        var copy = new MediaSummaryCache(); copy.Load(cache.Snapshot());
        Assert.Equal(3, copy.Count);
        Assert.True(copy.TryGet(P("f5.mp4"), new FileFingerprint(5, 5), out var s));
        Assert.Equal(6L, s.DurationMs);
    }

    [Fact]
    public async Task The_metadata_service_reads_once_then_uses_the_cache_until_the_file_changes()
    {
        string file = P("clip.mp4");
        File.WriteAllText(file, "12345");
        var inspector = new CountingInspector();
        var service = new LibraryMetadataService(new MediaInspectionService(inspector), new MediaSummaryCache());

        var first = await service.GetAsync(file, CancellationToken.None);
        Assert.Equal(ParseOutcome.Done, first.Outcome);
        Assert.False(first.FromCache);
        Assert.Equal(90_000L, first.Summary!.DurationMs);
        Assert.Equal(1920, first.Summary.Width);
        Assert.Equal(29.97, first.Summary.FrameRate!.Value, 2);
        Assert.Null(first.Summary.SampleRate);                                  // the file reported no audio: nothing invented

        var second = await service.GetAsync(file, CancellationToken.None);
        Assert.True(second.FromCache);
        Assert.Equal(1, inspector.Calls);

        File.WriteAllText(file, "123456789");                                   // the file changes (size and time)
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
        var third = await service.GetAsync(file, CancellationToken.None);
        Assert.False(third.FromCache);
        Assert.Equal(2, inspector.Calls);

        var missing = await service.GetAsync(P("nope.mp4"), CancellationToken.None);
        Assert.Equal(ParseOutcome.NotAttempted, missing.Outcome);
        Assert.Null(missing.Summary);
    }

    [Fact]
    public async Task A_stale_metadata_request_is_cancelled_before_it_reads_anything()
    {
        string file = P("clip.mp4"); File.WriteAllText(file, "1");
        var inspector = new CountingInspector();
        var service = new LibraryMetadataService(new MediaInspectionService(inspector), new MediaSummaryCache());
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetAsync(file, cts.Token));
        Assert.Equal(0, inspector.Calls);
    }

    private sealed class CountingInspector : IMediaInspector
    {
        public int Calls;
        public Task<RawMediaScan> ScanAsync(string path, int timeoutMs, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var video = new VideoStreamInfo(0, null, null, "H.264", "avc1", null, 0, 0, 0, 1920, 1080, 1, 1, 30000, 1001, null, null, null);
            return Task.FromResult(new RawMediaScan(ParseOutcome.Done, null, true, 90_000, "File", path, new[] { video },
                Array.Empty<AudioStreamInfo>(), Array.Empty<SubtitleStreamInfo>(), 0, Array.Empty<MetadataEntry>()));
        }
    }

    [Fact]
    public void Summary_leaves_unknown_values_unknown()
    {
        var empty = MediaSummary.From(RawMediaScan.Empty(ParseOutcome.Done));
        Assert.Null(empty.DurationMs); Assert.Null(empty.Width); Assert.Null(empty.FrameRate); Assert.Null(empty.AudioCodec); Assert.Null(empty.BitrateBps);

        var audio = new AudioStreamInfo(1, null, null, "MPEG Audio layer 3", "mpga", null, 192_000, 0, 0, 2, 44100);
        var scan = new RawMediaScan(ParseOutcome.Done, null, true, 215_000, null, null, Array.Empty<VideoStreamInfo>(), new[] { audio },
            Array.Empty<SubtitleStreamInfo>(), 0, new[] { new MetadataEntry("Artist", "Artist", " Someone "), new MetadataEntry("Album", "Album", "  ") });
        var s = MediaSummary.From(scan);
        Assert.Equal(215_000L, s.DurationMs);
        Assert.Equal(44100, s.SampleRate); Assert.Equal(2, s.Channels); Assert.Equal(192_000, s.BitrateBps);
        Assert.Equal("Someone", s.Artist);
        Assert.Null(s.Album);
        Assert.Null(s.VideoCodec);
    }

    [Fact]
    public void View_builder_attaches_play_times_and_only_valid_cached_facts()
    {
        var rec = Rec(P("a.mp4"), size: 10, modified: new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));
        var cache = new MediaSummaryCache();
        cache.Put(rec.Path, new FileFingerprint(10, rec.ModifiedUtc!.Value.Ticks), Dur(7000));
        var played = LibraryViewBuilder.PlayedFrom(new[]
        {
            new RecentEntry { Path = P("sub", "..", "a.mp4"), LastOpened = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc) },
            new RecentEntry { Path = rec.Path, LastOpened = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc) },
        });
        var row = LibraryViewBuilder.BuildRows(new[] { rec }, cache, played).Single();
        Assert.Equal(7000L, row.DurationMs);
        Assert.Equal(new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc), row.LastPlayedUtc!.Value);   // newest history entry wins
    }
}
