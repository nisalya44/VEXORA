using System.IO.Compression;
using System.Net;
using System.Text;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class EpgTests
{
    private static readonly DateTime T = new(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
    private static string Stamp(DateTime t) => t.ToString("yyyyMMddHHmmss") + " +0000";
    private static string Show(string ch, DateTime start, DateTime? stop, string title) =>
        $"<programme channel=\"{ch}\" start=\"{Stamp(start)}\"{(stop is { } s ? $" stop=\"{Stamp(s)}\"" : "")}><title>{title}</title></programme>";
    private static string Tv(string body) => "<?xml version=\"1.0\"?><!DOCTYPE tv SYSTEM \"http://example.invalid/xmltv.dtd\"><tv>" + body + "</tv>";
    private static string Channel(string id, string name) => $"<channel id=\"{id}\"><display-name>{name}</display-name></channel>";
    private static EpgData Parse(string xml, EpgLimits? l = null) => EpgParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)), l);
    private static string Temp() => Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void Times_convert_to_utc()
    {
        Assert.True(EpgParser.TryParseTime("20261221183000 +0530", out var a, out _));
        Assert.Equal(T.AddHours(-5), a);
        Assert.True(EpgParser.TryParseTime("20261221130000 -0500", out var b, out _));
        Assert.Equal(T, b);
        Assert.True(EpgParser.TryParseTime("20261221180000", out var c, out _));
        Assert.Equal(T, c);
        Assert.False(EpgParser.TryParseTime("20261221180000 IST", out _, out var warning));
        Assert.True(warning != null);
        Assert.False(EpgParser.TryParseTime("2026", out _, out _));
    }

    [Fact]
    public void Parser_keeps_good_records_and_skips_bad_ones()
    {
        var d = Parse(Tv(Channel("a", "Alpha") + Show("a", T, T.AddHours(1), "News") + Show("a", T, T.AddHours(-1), "Backwards")
            + Show("zz", T, null, "Orphan") + Show("a", T.AddHours(1), null, "Open")));
        Assert.Equal(2, d.Programmes.Count);
        Assert.Equal(2, d.Skipped);
        Assert.True(d.Programmes[1].StopUtc == null);
    }

    [Fact]
    public void Parser_refuses_entities_and_broken_xml_and_honours_limits()
    {
        Assert.Throws<InvalidOperationException>(() => Parse("<!DOCTYPE tv [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><tv><channel id=\"&x;\"/></tv>"));
        Assert.Throws<InvalidOperationException>(() => Parse("<tv><channel id=\"a\">"));
        var d = Parse(Tv(Channel("a", "Alpha") + Show("a", T, null, new string('x', 50)) + Show("a", T, null, "two")), new EpgLimits(MaxProgrammes: 1, MaxTitle: 10));
        Assert.Equal(1, d.Programmes.Count);
        Assert.Equal(10, d.Programmes[0].Titles[0].Value.Length);
    }

    [Fact]
    public void Matching_never_guesses()
    {
        var guide = new List<EpgChannel> { new("alpha.lk", new() { new(null, "Alpha TV") }, null, null), new("n1", new() { new(null, "News") }, null, null), new("n2", new() { new(null, "News") }, null, null) };
        var sources = new List<(string, List<EpgChannel>)> { ("s", guide) };
        var channels = new[] { new IptvChannel { Id = "1", Title = "x", TvgId = "ALPHA.lk" }, new IptvChannel { Id = "2", Title = "alpha-tv" },
            new IptvChannel { Id = "3", Title = "News" }, new IptvChannel { Id = "4", Title = "Alpha TV", TvgId = "other" } };
        var m = EpgMatcher.Match(channels, sources, new List<EpgMapping>());
        Assert.Equal(EpgMatchKind.TvgId, m["1"].Kind);
        Assert.Equal(EpgMatchKind.Name, m["2"].Kind);
        Assert.Equal(EpgMatchKind.Ambiguous, m["3"].Kind);
        Assert.Equal(EpgMatchKind.None, m["4"].Kind);
        m = EpgMatcher.Match(channels, sources, new List<EpgMapping> { new("3", "s", "n2", T), new("1", "gone", "alpha.lk", T) });
        Assert.Equal("n2", m["3"].Key!.Value.XmlTvId);
        Assert.Equal(EpgMatchKind.None, m["1"].Kind);
    }

    [Fact]
    public void Now_next_gaps_and_open_ends()
    {
        var d = Parse(Tv(Channel("a", "Alpha") + Show("a", T, T.AddHours(1), "One") + Show("a", T.AddHours(2), null, "Two")));
        var s = new EpgSchedule(new[] { ("s", d) });
        var key = new EpgKey("s", "a");
        Assert.Equal("One", s.Current(key, T.AddMinutes(30))!.Titles[0].Value);
        Assert.Equal(50.0, EpgSchedule.Progress(s.Current(key, T.AddMinutes(30))!, T.AddMinutes(30))!.Value);
        Assert.True(s.Current(key, T.AddMinutes(90)) == null);
        Assert.Equal("Two", s.Next(key, T.AddMinutes(90))!.Titles[0].Value);
        Assert.True(EpgSchedule.Progress(s.Current(key, T.AddHours(3))!, T.AddHours(3)) == null);
        Assert.True(s.Current(key, T.AddHours(30)) == null);
    }

    [Fact]
    public async Task Store_imports_gzip_persists_and_keeps_the_guide_after_a_failure()
    {
        var dir = Temp();
        var file = Path.Combine(dir, "guide.xml.gz");
        var now = DateTime.UtcNow;
        using (var z = new GZipStream(File.Create(file), CompressionMode.Compress))
            z.Write(Encoding.UTF8.GetBytes(Tv(Channel("a", "Alpha") + Show("a", now, now.AddHours(1), "Live"))));
        var store = new EpgStore(dir);
        await store.PutSourceAsync(null, "Local", file, true, 0);
        var id = store.Sources[0].Id;
        await store.RefreshAsync(id);
        Assert.Equal("OK", store.Sources[0].LastResult);
        File.WriteAllText(file, "<tv><broken");
        await store.RefreshAsync(id);
        Assert.True(store.Sources[0].LastResult.StartsWith("Failed"));
        var reopened = new EpgStore(dir);
        await reopened.LoadAsync();
        Assert.Equal(1, reopened.EnabledData()[0].Data.Programmes.Count);
    }

    [Fact]
    public async Task Failed_download_reports_without_leaking_the_address()
    {
        var store = new EpgStore(Temp(), new XmlTvImporter(handler: new Fail()));
        await store.PutSourceAsync(null, "Remote", "https://guide.example/x.xml?token=SECRET", true, 0);
        await store.RefreshAsync(store.Sources[0].Id);
        Assert.True(store.Sources[0].LastResult.Contains("404"));
        Assert.True(!(store.Sources[0].LastResult + store.Sources[0].SafeLocation).Contains("SECRET"));
    }

    private sealed class Fail : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
