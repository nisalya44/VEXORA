using System.IO.Compression;
using System.Net;
using System.Text;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class SubtitleFinderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-finder-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private const string Video = "Dune.Part.Two.2024.1080p.BluRay.x265-GRP.mkv";
    private static readonly byte[] Srt = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHi\n");
    private static SubtitleSearchRequest Request(string file = Video) => new(file, file, 1000, null, "en");
    private static SubtitleSearchResult R(string release, string provider = "A", bool hash = false, string lang = "en", string? key = null, double? score = null) =>
        new() { Provider = provider, DownloadKey = key ?? release, ReleaseName = release, Language = lang, HashMatch = hash, ProviderScore = score };

    [Fact] public void Hash_needs_128k_and_adds_size_and_words()
    {
        Assert.Null(MovieHash.Compute(new MemoryStream(new byte[131071])));
        var data = new byte[131072];
        Assert.Equal("0000000000020000", MovieHash.Compute(new MemoryStream(data)));
        data[0] = 1; data[131064] = 2;
        Assert.Equal("0000000000020003", MovieHash.Compute(new MemoryStream(data)));
    }

    [Theory]
    [InlineData("Show.Name.S01E02.720p.WEB-DL.x264-ABC.mkv", 1, 2)]
    [InlineData("Show Name 1x02 HDTV.mp4", 1, 2)]
    [InlineData("Show Name Season 3 Episode 11.mkv", 3, 11)]
    public void Parses_episodes(string name, int season, int episode)
    {
        var r = ReleaseInfo.Parse(name);
        Assert.Equal(season, r.Season); Assert.Equal(episode, r.Episode); Assert.Equal("show name", r.Title);
    }

    [Fact] public void Parses_release_details()
    {
        var r = ReleaseInfo.Parse(Video);
        Assert.Equal("dune part two", r.Title); Assert.Equal(2024, r.Year); Assert.Equal("1080p", r.Resolution);
        Assert.Equal("bluray", r.Source); Assert.Equal("h265", r.Codec); Assert.Equal("grp", r.Group);
        Assert.Null(ReleaseInfo.Parse("Holiday clip.mp4").Resolution);
    }

    [Fact] public void Hash_beats_exact_name_which_beats_others_and_score_is_not_a_hash()
    {
        var list = SubtitleMatchEvaluator.Rank(Request(), new[]
        {
            R("Dune Part Two 2024"), R("Dune.Part.Two.2024.1080p.BluRay.x264-OTHER", score: 0.99),
            R("Dune.Part.Two.2024.1080p.BluRay.x265-GRP"), R("something else entirely", hash: true)
        });
        Assert.Equal(new[] { MatchLevel.Hash, MatchLevel.ExactName, MatchLevel.Strong, MatchLevel.TitleOnly }, list.Select(r => r.Level));
    }

    [Fact] public void Drops_other_episodes_titles_and_languages()
    {
        var list = SubtitleMatchEvaluator.Rank(Request("Show.S01E02.720p.HDTV-ABC.mkv"), new[]
        {
            R("Show.S01E03.720p.HDTV-ABC"), R("Other.S01E02.720p.HDTV-ABC"), R("Show.S01E02.720p.HDTV-ABC", lang: "fr"), R("Show.S01E02.HDTV")
        });
        Assert.Equal("Show.S01E02.HDTV", Assert.Single(list).ReleaseName);
    }

    [Fact] public void Merges_same_release_across_providers_only()
    {
        var list = SubtitleMatchEvaluator.Rank(Request(), new[] { R(Video, "A", key: "1"), R(Video, "A", key: "2"), R(Video, "B") });
        Assert.Equal(2, list.Count);
        Assert.Contains("+ B", list[0].AlsoOn);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Seen.Add(request); return Task.FromResult(reply(request)); }
    }
    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact] public async Task OpenSubtitles_reads_the_hash_flag_and_one_failure_keeps_other_results()
    {
        var good = new Handler(_ => Ok("""{"data":[{"attributes":{"language":"en","release":"X","moviehash_match":true,"files":[{"file_id":7}]}}]}"""));
        var bad = new Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var manager = new SubtitleProviderManager(new ISubtitleProvider[]
        { new OpenSubtitlesProvider(new HttpClient(good), () => "k"), new SubdlProvider(new HttpClient(bad), () => "k") });
        var status = new Dictionary<string, string>();
        var list = await manager.SearchAsync(Request(), (s, _) => status[s.Provider] = s.Text, default);
        Assert.Equal(MatchLevel.Hash, Assert.Single(list).Level);
        Assert.Contains("Rate limit", status["SubDL"]);
    }

    [Fact] public async Task Podnapisi_works_without_a_key_and_picks_the_closest_release()
    {
        var h = new Handler(_ => Ok("""{"data":[{"id":"ab12","language":"en","flags":[],"movie":{"title":"Dune: Part Two","year":2024},"releases":["Dune.Part.Two.2024.720p.WEB","Dune.Part.Two.2024.1080p.BluRay.x265-GRP"],"custom_releases":[]}]}"""));
        var manager = new SubtitleProviderManager(new ISubtitleProvider[] { new PodnapisiProvider(new HttpClient(h)), new OpenSubtitlesProvider(new HttpClient(h), () => null) });
        var seen = new List<string>();
        var found = Assert.Single(await manager.SearchAsync(Request(), (s, _) => seen.Add(s.Provider), default));
        Assert.Equal(MatchLevel.ExactName, found.Level);
        Assert.DoesNotContain("OpenSubtitles", string.Join(",", seen));
        Assert.Single(h.Seen);
    }

    [Fact] public async Task Addic7ed_finds_episodes_and_never_claims_an_exact_name()
    {
        var h = new Handler(m => Ok(m.RequestUri!.AbsolutePath.StartsWith("/shows/")
            ? """{"shows":[{"id":"abc","name":"Show Name"}]}"""
            : """{"matchingSubtitles":[{"version":"720p.HDTV.ABC","completed":true,"downloadUri":"/subtitles/download/x1"}]}"""));
        var p = new Addic7edProvider(new HttpClient(h));
        var request = Request("Show.Name.S01E02.720p.HDTV.ABC.mkv");
        var found = Assert.Single(SubtitleMatchEvaluator.Rank(request, await p.SearchAsync(request, default)));
        Assert.Equal(MatchLevel.Strong, found.Level);
        Assert.Equal("/subtitles/get/abc/1/2/eng", h.Seen[1].RequestUri!.AbsolutePath);
    }

    [Fact] public async Task Addic7ed_skips_movies()
    {
        var h = new Handler(_ => Ok("{}"));
        Assert.Equal(0, (await new Addic7edProvider(new HttpClient(h)).SearchAsync(Request(), default)).Count);
        Assert.Equal(0, h.Seen.Count);
    }

    [Fact] public async Task SubDL_score_stays_separate_from_hash()
    {
        var h = new Handler(_ => Ok("""{"status":true,"match":{"title":"Dune Part Two","year":2024},"subtitles":[{"release_name":"Dune.Part.Two.2024.WEB","lang":"EN","match_score":1,"url":"/subtitle/a.zip"}]}"""));
        var found = await new SubdlProvider(new HttpClient(h), () => "k").SearchAsync(Request(), default);
        Assert.False(found[0].HashMatch); Assert.Equal(1.0, found[0].ProviderScore); Assert.Equal("en", found[0].Language);
    }

    [Fact] public async Task Cancelled_search_throws()
    {
        var manager = new SubtitleProviderManager(new ISubtitleProvider[] { new SubdlProvider(new HttpClient(new Handler(_ => Ok("{}"))), () => "k") });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.SearchAsync(Request(), null, new CancellationToken(true)));
    }

    [Fact] public async Task Download_never_leaves_the_provider_or_leaks_the_key()
    {
        var h = new Handler(_ => { var r = new HttpResponseMessage(HttpStatusCode.Found); r.Headers.Location = new Uri("https://evil.example/x"); return r; });
        var p = new SubdlProvider(new HttpClient(h), () => "secret");
        await Assert.ThrowsAsync<SubtitleException>(() => p.DownloadAsync(R("x", key: "/subtitle/a.zip"), default));
        Assert.Null(Assert.Single(h.Seen).Headers.Authorization);
        await Assert.ThrowsAsync<SubtitleException>(() => p.DownloadAsync(R("x", key: "https://subdl.com.evil.example/a"), default));
    }

    private static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var f in files) { using var s = z.CreateEntry(f.Name).Open(); s.Write(f.Data); }
        return ms.ToArray();
    }

    [Fact] public void Rejects_bad_downloads()
    {
        var v = ReleaseInfo.Parse(Video);
        foreach (var bad in new[] { Array.Empty<byte>(), Encoding.UTF8.GetBytes("<html>00:00:01,000 --> 00:00:02,000</html>"),
                     Encoding.UTF8.GetBytes("hello"), Zip(("../evil.srt", Srt)), Zip(("a.exe", Srt)), new byte[SubtitleValidator.MaxDownload + 1],
                     Zip(("big.srt", new byte[SubtitleValidator.MaxSubtitle + 1])), new byte[] { (byte)'P', (byte)'K', 1, 2 } })
            Assert.Throws<SubtitleException>(() => SubtitleValidator.Extract(bad, v));
    }

    [Fact] public void Picks_the_right_episode_from_a_pack()
    {
        var other = Encoding.UTF8.GetBytes("1\n00:00:03,000 --> 00:00:04,000\nNo\n");
        var file = SubtitleValidator.Extract(Zip(("Show.S01E01.srt", other), ("Show.S01E02.srt", Srt)), ReleaseInfo.Parse("Show.S01E02.mkv"));
        Assert.Equal(Srt, file.Data);
    }

    [Fact] public void Never_overwrites_and_leaves_no_partial_files()
    {
        var video = Path.Combine(_dir, "Movie.mkv");
        File.WriteAllText(Path.Combine(_dir, "Movie.en.srt"), "mine");
        var saved = SubtitleInstaller.Save(new SubtitleFile(Srt, "srt"), video, "en");
        Assert.EndsWith("Movie.en.2.srt", saved);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(_dir, "Movie.en.srt")));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact] public void Failed_install_reports_an_error() =>
        Assert.ThrowsAny<IOException>(() => SubtitleInstaller.Save(new SubtitleFile(Srt, "srt"), Path.Combine(_dir, "Movie.mkv"), "en", Path.Combine(_dir, "missing")));

    [Fact] public void Keys_are_not_stored_in_plain_text()
    {
        byte[] Flip(byte[] b) => b.Select(x => (byte)(x ^ 0x5A)).ToArray();     // stand-in for DPAPI
        var store = new SubtitleKeyStore(_dir, Flip, Flip);
        store.Set("SubDL", "topsecret");
        Assert.Equal("topsecret", store.Get("SubDL"));
        Assert.DoesNotContain("topsecret", File.ReadAllText(Path.Combine(_dir, "subtitle-keys.dat")));
    }
}
