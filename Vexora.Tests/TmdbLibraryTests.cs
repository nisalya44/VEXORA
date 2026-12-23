using System.Net;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class TmdbLibraryTests
{
    private sealed class Fake(Func<Uri, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public readonly List<Uri> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
        { Seen.Add(r.RequestUri!); return Task.FromResult(reply(r.RequestUri!)); }
    }
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static HttpResponseMessage Bytes(params byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };
    private static string Temp() => Directory.CreateTempSubdirectory().FullName;
    private static ParsedTitle Movie(string path) => MediaTitleParser.Parse(path);
    private static readonly OnlineMatch Heat = new(949, false, "Heat", "1995-12-15", "o", "/p.jpg");

    [Fact] public async Task Movie_details_and_images_parse()
    {
        var handler = new Fake(_ => Json("""
            {"id":949,"title":"Heat","original_title":"Heat","release_date":"1995-12-15","runtime":170,"original_language":"en",
             "vote_average":7.9,"vote_count":7000,"genres":[{"name":"Crime"},{"name":"Drama"}],"poster_path":"/p.jpg","backdrop_path":"/b.jpg",
             "images":{"posters":[{"file_path":"/p.jpg"},{"file_path":"/p2.jpg"},{"file_path":"/../x.jpg"}],"backdrops":[{"file_path":"/b2.jpg"}]}}
            """));
        var (m, art) = await new TmdbClient("", handler).Details(Heat);
        Assert.Equal("Crime, Drama", m.Genres);
        Assert.Equal(170, m.Runtime);
        Assert.Equal(7000, m.Votes);
        Assert.Equal(["/p.jpg", "/p2.jpg"], art.Posters);
        Assert.Equal(["/b.jpg", "/b2.jpg"], art.Backdrops);
        Assert.Contains("append_to_response=images", handler.Seen[0].Query);
    }

    [Fact] public async Task Series_details_include_season_posters()
    {
        var (m, art) = await new TmdbClient("", new Fake(_ => Json("""
            {"id":5,"name":"Dark","original_name":"Dark","first_air_date":"2017-12-01","last_air_date":"2020-06-27",
             "number_of_seasons":3,"number_of_episodes":26,"seasons":[{"season_number":1,"poster_path":"/s1.jpg"},{"season_number":0,"poster_path":null}]}
            """))).Details(new(5, true, "Dark", "", "", null));
        Assert.Equal((3, 26, "2020-06-27"), (m.Seasons, m.Episodes, m.EndDate));
        Assert.Equal("/s1.jpg", Assert.Single(art.SeasonPosters).Value);
    }

    [Fact] public async Task Season_matches_known_episodes_only()
    {
        var season = await new TmdbClient("", new Fake(_ => Json("""
            {"season_number":0,"name":"Specials","episodes":[{"episode_number":1,"name":"One","still_path":"/s.jpg","runtime":null},{"episode_number":3,"name":"Three"}]}
            """))).Season(5, 0);
        Assert.Equal("One", season.Episode(1)!.Name);
        Assert.Null(season.Episode(2));
        Assert.Equal("Three", season.Episode(3)!.Name);
    }

    [Theory] [InlineData("{}")] [InlineData("{\"season_number\":2,\"episodes\":[]}")]
    public async Task Wrong_season_reply_is_rejected(string body)
        => await Assert.ThrowsAsync<TmdbException>(() => new TmdbClient("", new Fake(_ => Json(body))).Season(5, 1));

    [Theory] [InlineData("/a.jpg", true)] [InlineData("/a.svg", false)] [InlineData("/../a.jpg", false)]
    [InlineData("https://evil.test/a.jpg", false)] [InlineData("/a.jpg\n", false)]
    public void Image_paths_are_validated(string path, bool valid) => Assert.Equal(valid, TmdbClient.IsImagePath(path));

    [Fact] public async Task Images_are_cached_checked_and_kept_on_failed_refresh()
    {
        var reply = Bytes(0xFF, 0xD8, 0xFF, 1);
        var handler = new Fake(_ => reply);
        var client = new TmdbClient("", handler);
        var cache = Temp();
        var file = await client.Image("/a.jpg", "w1280", cache);
        Assert.Equal(file, await client.Image("/a.jpg", "w1280", cache));
        Assert.Single(handler.Seen);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/a.jpg", handler.Seen[0].ToString());
        reply = new(HttpStatusCode.InternalServerError);
        Assert.Equal(file, await client.Image("/a.jpg", "w1280", cache, refresh: true));
        reply = Bytes(0xFF, 0xD8, 0xFF, 2);
        await client.Image("/a.jpg", "w1280", cache, refresh: true);
        Assert.Equal(2, File.ReadAllBytes(file!)[3]);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
    }

    [Fact] public async Task Oversized_or_non_image_replies_are_not_cached()
    {
        var big = new byte[TmdbClient.MaxImageBytes + 1];
        big[0] = 0xFF; big[1] = 0xD8; big[2] = 0xFF;
        Assert.Null(await new TmdbClient("", new Fake(_ => Bytes(big))).Image("/a.jpg", "w342", Temp()));
        Assert.Null(await new TmdbClient("", new Fake(_ => Json("<html>"))).Image("/a.jpg", "w342", Temp()));
        Assert.Null(await new TmdbClient("", new Fake(_ => Bytes(0xFF, 0xD8, 0xFF))).Image("/a.jpg", "original", Temp()));
    }

    [Fact] public void Renamed_movie_keeps_its_match_old_and_new_entries()
    {
        var store = new OnlineMatchStore(Temp());
        store.Set("/m/Heat.1995.1080p.mkv", Heat);                       // saved by the previous version
        Assert.Equal(949, store.Find(Movie("/m/Heat (1995).mkv"))!.Id);
        Assert.Null(store.Find(Movie("/m/Heat (1986).mkv")));
        Assert.Null(store.Find(Movie("/m/Heat.mkv")));                   // no year: ask for a rematch
        store.Save(Movie("/m/Le Samourai (1967).mkv"), new(5, false, "Le Samouraï", "1967-10-25", "", null));
        Assert.Equal(5, store.Find(Movie("/n/le_samourai_1967.mp4"))!.Id);
    }

    [Fact] public void Ambiguous_duplicates_are_not_associated()
    {
        var store = new OnlineMatchStore(Temp());
        store.Set("/a/Heat (1995).mkv", Heat);
        store.Set("/b/Heat (1995).mkv", Heat with { Id = 7 });
        Assert.Null(store.Find(Movie("/c/Heat (1995).mkv")));
        Assert.Equal(7, store.Find(Movie("/b/Heat (1995).mkv"))!.Id);
    }

    [Fact] public void Clearing_a_renamed_movie_stays_cleared()
    {
        var store = new OnlineMatchStore(Temp());
        store.Set("/m/Heat.1995.mkv", Heat);
        store.Clear(Movie("/m/Heat (1995).mkv"));
        Assert.Null(store.Find(Movie("/m/Heat (1995).mkv")));
    }

    [Fact] public void Series_match_survives_episode_renames()
    {
        var store = new OnlineMatchStore(Temp());
        store.Save(Movie("/t/Dark.S01E01.mkv"), new(5, true, "Dark", "2017-12-01", "", null));
        Assert.Equal(5, store.Find(Movie("/t/Dark - 1x02 - Lies.mkv"))!.Id);
    }

    [Fact] public void Old_files_load_and_a_damaged_file_recovers()
    {
        var dir = Temp();
        var path = Path.Combine(dir, "tmdb-matches.json");
        File.WriteAllText(path, """{"a":{"Id":1,"Tv":false,"Title":"A","Date":"","Overview":"","Poster":null,"Rating":0,"Extra":"x"}}""");
        var store = new OnlineMatchStore(dir);
        Assert.Equal("x", store.Load()["a"].Extra);
        store.Set("b", Heat);
        File.WriteAllText(path, "broken");
        Assert.Equal(1, store.Load()["a"].Id);                          // from the backup
        store.Set("c", Heat);
        Assert.True(File.Exists(path + ".corrupt"));
        Assert.Equal(1, store.Load()["a"].Id);
    }

    [Fact] public void Refresh_keeps_chosen_artwork()
    {
        var old = Heat with { Poster = "/mine.jpg", PosterChosen = true, Backdrop = "/old.jpg" };
        var fresh = Heat with { Poster = "/new.jpg", Backdrop = "/new-b.jpg" };
        Assert.Equal(("/mine.jpg", "/old.jpg"), (old.Refreshed(fresh, false).Poster, old.Refreshed(fresh, false).Backdrop));
        Assert.Equal(("/mine.jpg", "/new-b.jpg"), (old.Refreshed(fresh, true).Poster, old.Refreshed(fresh, true).Backdrop));
    }

    [Fact] public void Cached_details_read_back_offline()
    {
        var cache = new TmdbCache(Temp());
        cache.SaveSeason(5, new(1, "S1", "", "", null, [new(1, "One", "", "", 50, 8, null)]));
        cache.SaveArtwork(true, 5, new(["/p.jpg"], [], new() { [1] = "/s.jpg" }));
        Assert.Equal("One", cache.Season(5, 1)!.Episode(1)!.Name);
        Assert.Equal("/s.jpg", cache.Artwork(true, 5)!.SeasonPosters[1]);
        Assert.Null(cache.Season(5, 2));
    }
}
