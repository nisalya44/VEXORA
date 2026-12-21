using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class IptvTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static M3uParseResult Parse(string s) => M3u.ParsePlaylist(s, Path.GetTempPath());
    private static IptvImportReport Import(IptvCatalog c, string body, string file = "a.m3u") => c.Import(file, "A", Parse(body), _ => true, Now);
    private const string Two = "#EXTM3U\n#EXTINF:-1 tvg-id=\"one\" group-title=\"News\",One\nhttp://h.test/1?t=a\n#EXTINF:-1,Two\nhttp://h.test/2\n";

    [Fact] public void ReadsQuotedAndUnquotedAttributes()
    {
        var e = Parse("#EXTINF:-1 tvg-id=x.1 tvg-name=\"A, B\" tvg-logo=\"http://l/a.png\" tvg-chno=7 tvg-language=\"English\" tvg-country=LK group-title=\"News, World\",Title, with comma\nhttp://h.test/a").Entries[0];
        Assert.Equal("Title, with comma", e.Title);
        Assert.Equal(new IptvMeta("x.1", "A, B", "http://l/a.png", "News, World", "7", "English", "LK"), e.Meta);
    }

    [Fact] public void ExtGrpIsOnlyAFallback()
    {
        var e = Parse("#EXTINF:-1,A\n#EXTGRP:Sport\nhttp://h.test/a\n#EXTINF:-1 group-title=\"News\",B\n#EXTGRP:Sport\nhttp://h.test/b\n#EXTINF:-1,C\nhttp://h.test/c").Entries;
        Assert.Equal("Sport", e[0].Meta!.Group);
        Assert.Equal("News", e[1].Meta!.Group);
        Assert.Null(e[2].Meta);
    }

    [Fact] public void MalformedAndOversizedValuesDoNotBreakTheList()
    {
        var r = Parse($"#EXTINF:-1 tvg-id=\"open,Broken\nhttp://h.test/a\n#EXTINF:-1 = junk \"q,q\" tvg-name=\"{new string('n', 900)}\",Ok\nhttp://h.test/b\n#EXTVLCOPT:http-user-agent=x\nftp://h.test/c");
        Assert.Equal(2, r.Entries.Count);
        Assert.Equal("Broken", r.Entries[0].Title);
        Assert.Equal("Ok", r.Entries[1].Title);
        Assert.Equal(M3u.MaxValueLength, r.Entries[1].Meta!.TvgName!.Length);
        Assert.Equal(1, r.Skipped);
    }

    [Fact] public void ExportRoundTripsMetadataAndSignedUrls()
    {
        var meta = new IptvMeta("id", "Na\"me", "http://l/a.png?x=1&y=2", "News, World", "5.1");
        var text = M3u.Write(new[] { new M3uEntry("http://u:p@h.test/live?sig=a%2Fb&e=1", "T, 1", meta), new M3uEntry("ftp://h.test/x", "no") });
        var e = Assert.Single(Parse(text).Entries);
        Assert.Equal("http://u:p@h.test/live?sig=a%2Fb&e=1", e.Source);
        Assert.Equal("T, 1", e.Title);
        Assert.Equal(meta with { TvgName = "Na'me" }, e.Meta);
    }

    [Fact] public void DedupesWithinAPlaylistButNotAcrossPlaylists()
    {
        var c = new IptvCatalog();
        var r = Import(c, Two + "#EXTINF:-1,Again\nhttp://h.test/2\n");
        Import(c, Two, "b.m3u");
        Assert.Equal(1, r.Duplicates);
        Assert.Equal(4, c.Visible.Count());
    }

    [Fact] public void RefreshKeepsUserDecisions()
    {
        var c = new IptvCatalog();
        Import(c, Two);
        var one = c.Visible.First(x => x.Title == "One");
        var two = c.Visible.First(x => x.Title == "Two");
        c.SetFavorite(one.Id, true); c.SetTitle(one.Id, "Mine"); c.SetTags(one.Id, new[] { "hd", "HD" }); c.SetFavorite(two.Id, true);
        var r = Import(c, "#EXTINF:-1 tvg-id=\"one\",One HD\nhttp://h.test/1?t=new\n#EXTINF:-1,Three\nhttp://h.test/3\n");
        Assert.Equal((1, 1, 1), (r.Added, r.Updated, r.Removed));
        Assert.Equal(("Mine", true, "http://h.test/1?t=new"), (one.DisplayTitle, one.IsFavorite, one.Url));
        Assert.Single(one.Tags);
        Assert.True(two.Missing && two.IsFavorite);
    }

    [Fact] public void RotatedTokenStillMatchesButATitleAloneDoesNot()
    {
        var c = new IptvCatalog();
        Import(c, "#EXTINF:-1,A\nhttp://h.test/a?t=1\n#EXTINF:-1,B\nhttp://h.test/old\n");
        var a = c.Visible.First(); c.SetFavorite(a.Id, true);
        var r = Import(c, "#EXTINF:-1,A\nhttp://h.test/a?t=2\n#EXTINF:-1,B\nhttp://other.test/new\n");
        Assert.Equal((1, 1, 1), (r.Added, r.Updated, r.Removed));
        Assert.True(c.Visible.First(x => x.Title == "A").IsFavorite);
    }

    [Fact] public void HiddenChannelsStayHiddenAndEmptyRefreshChangesNothing()
    {
        var c = new IptvCatalog();
        Import(c, Two);
        c.Hide(c.Visible.First().Id);
        Import(c, Two);
        Assert.Single(c.Visible);
        Assert.Throws<InvalidOperationException>(() => Import(c, "#EXTM3U\n"));
        Assert.Single(c.Visible);
    }

    [Fact] public void SearchFilterAndSort()
    {
        var c = new IptvCatalog();
        Import(c, "#EXTINF:-1 tvg-chno=10,Zed\nhttp://u:secret@h.test/z\n#EXTINF:-1 tvg-chno=2 group-title=\"News\",Abc\nhttp://h.test/a?token=hidden\n");
        List<IptvChannel> Q(IptvScope s = IptvScope.All, string? key = null, string? search = null, IptvSort sort = IptvSort.ChannelNumber) => IptvQuery.Apply(c.Visible, s, key, search, sort);
        Assert.Equal("Abc", Q()[0].Title);
        Assert.Equal("Zed", Q(sort: IptvSort.NameDescending)[0].Title);
        Assert.Equal("Zed", Q(IptvScope.Group, IptvChannel.Uncategorized).Single().Title);
        Assert.Empty(Q(search: "secret")); Assert.Empty(Q(search: "hidden"));
        Assert.Equal(2, Q(search: "h.test").Count);
        Assert.Empty(Q(IptvScope.Favorites)); Assert.Empty(Q(IptvScope.Recent));
        c.MarkPlayed("http://h.test/a?token=hidden", Now);
        Assert.Equal("Abc", Q(IptvScope.Recent).Single().Title);
        Assert.Equal(2, Q(IptvScope.Playlist, c.Playlists[0].Id).Count);
        Assert.All(Q(), x => { Assert.DoesNotContain("secret", x.SafeUrl); Assert.DoesNotContain("token", x.SafeUrl); });
    }

    [Fact] public async Task StorePersistsConcurrentChangesAndRecoversFromCorruption()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var s = new IptvStore(dir);
        await s.UpdateAsync(c => Import(c, Two));
        var ids = (await s.SnapshotAsync())[0].Channels.Select(x => x.Id).ToList();
        await Task.WhenAll(ids.Select(id => s.UpdateAsync(c => { c.SetFavorite(id, true); return 0; })));
        Assert.All((await new IptvStore(dir).SnapshotAsync())[0].Channels, x => Assert.True(x.IsFavorite));
        File.WriteAllText(Path.Combine(dir, IptvStore.FileName), "{ broken");
        Assert.Equal(2, (await new IptvStore(dir).SnapshotAsync())[0].Channels.Count);
        Assert.True(File.Exists(Path.Combine(dir, IptvStore.FileName + ".corrupt")));
    }

    [Fact] public async Task StoreLoadsSparseDataAndNeverOverwritesANewerFile()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var file = Path.Combine(dir, IptvStore.FileName);
        var json = "{\"Version\":99,\"Playlists\":[{\"Name\":\"old\",\"Channels\":[{\"Url\":\"http://h.test/a\"},{\"Url\":5},null]}]}";
        File.WriteAllText(file, json);
        var s = new IptvStore(dir);
        var ch = Assert.Single((await s.SnapshotAsync())[0].Channels);
        await s.UpdateAsync(c => { c.SetFavorite(ch.Id, true); return 0; });
        Assert.NotNull(s.SaveError);
        Assert.Equal(json, File.ReadAllText(file));
    }
}
