using System.IO.Compression;
using System.Net;
using System.Text;
using Vexora.Core;
using Vexora.Infrastructure;
using Xunit;

namespace Vexora.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vexora-security-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);     // our own temporary folder

    private const string Key = "test-only-key";
    private static readonly byte[] Srt = Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHi\n");
    private static readonly ReleaseInfo Film = ReleaseInfo.Parse("Film.2024.mkv");
    private static SubtitleSearchRequest Request() => new("Film.2024.mkv", "Film.2024.mkv", 1000, null, "en");
    private static SubtitleSearchResult Result(string key = "/subtitle/a.zip", string provider = "SubDL") =>
        new() { Provider = provider, DownloadKey = key, ReleaseName = "Film.2024", Language = "en" };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public readonly List<(Uri Uri, bool Authorized)> Seen = new();
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> sync) : this((m, _) => Task.FromResult(sync(m))) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Seen.Add((message.RequestUri!, message.Headers.Contains("Authorization") || message.Headers.Contains("Api-Key")));
            return reply(message, token);
        }
    }

    private static HttpResponseMessage Redirect(string to)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
        return r;
    }
    private static HttpResponseMessage Body(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    private static SubdlProvider Subdl(Handler h, string key = Key) => new(new HttpClient(h), () => key);

    [Theory]
    [InlineData("https://evil.example/a")]
    [InlineData("https://subdl.com.evil.example/a")]
    [InlineData("http://dl.subdl.com/a")]
    [InlineData("https://dl.subdl.com:8443/a")]
    [InlineData("https://user:pw@dl.subdl.com/a")]
    public async Task Bad_redirects_are_never_requested(string to)
    {
        var h = new Handler(_ => Redirect(to));
        await Assert.ThrowsAsync<SubtitleException>(() => Subdl(h).DownloadAsync(Result(), default));
        Assert.Single(h.Seen);
    }

    [Fact] public async Task Key_is_dropped_when_redirected_off_the_api_host()
    {
        var h = new Handler(m => m.RequestUri!.Host == "api.subdl.com" ? Redirect("https://dl.subdl.com/f") : Body(Srt));
        await Subdl(h).DownloadAsync(Result("/api/f"), default);
        Assert.Equal(new[] { true, false }, h.Seen.Select(s => s.Authorized));
    }

    [Fact] public async Task A_client_that_followed_a_redirect_itself_is_refused()
    {
        var h = new Handler(_ => { var r = Body(Srt); r.RequestMessage = new(HttpMethod.Get, "https://evil.example/a"); return r; });
        await Assert.ThrowsAsync<SubtitleException>(() => Subdl(h).DownloadAsync(Result(), default));
    }

    [Fact] public async Task Oversized_responses_are_stopped_with_or_without_a_length()
    {
        var big = new byte[SubtitleValidator.MaxDownload + 1];
        await Assert.ThrowsAsync<SubtitleException>(() => Subdl(new Handler(_ => Body(big))).DownloadAsync(Result(), default));
        var unknown = new Handler(_ => new HttpResponseMessage { Content = new StreamContent(new NoLength(big)) });
        await Assert.ThrowsAsync<SubtitleException>(() => Subdl(unknown).DownloadAsync(Result(), default));
    }

    private sealed class NoLength(byte[] data) : MemoryStream(data) { public override bool CanSeek => false; }

    [Fact] public async Task A_key_with_line_breaks_is_not_sent_or_repeated()
    {
        var h = new Handler(_ => Body(Srt));
        var ex = await Assert.ThrowsAsync<SubtitleException>(() => Subdl(h, "abc\r\nInjected: 1").DownloadAsync(Result("/api/f"), default));
        Assert.DoesNotContain("abc", ex.Message);
        Assert.Empty(h.Seen);
    }

    private static Handler Hanging() => new(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Body(Srt); });

    [Fact] public async Task Timeout_is_reported_and_cancel_is_passed_on()
    {
        var manager = new SubtitleProviderManager(new ISubtitleProvider[] { Subdl(Hanging()) }, TimeSpan.FromMilliseconds(100));
        var ex = await Assert.ThrowsAsync<SubtitleException>(() => manager.DownloadAsync(Result(), Request(), default));
        Assert.Contains("timed out", ex.Message);
        using var cancel = new CancellationTokenSource(50);
        var slow = new SubtitleProviderManager(new ISubtitleProvider[] { Subdl(Hanging()) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.DownloadAsync(Result(), Request(), cancel.Token));
    }

    [Fact] public async Task Unexpected_errors_do_not_leak_their_message()
    {
        var h = new Handler((Func<HttpRequestMessage, HttpResponseMessage>)(_ => throw new InvalidOperationException("secret " + Key)));
        var manager = new SubtitleProviderManager(new ISubtitleProvider[] { Subdl(h) });
        var ex = await Assert.ThrowsAsync<SubtitleException>(() => manager.DownloadAsync(Result(), Request(), default));
        Assert.DoesNotContain(Key, ex.ToString());
    }

    private static byte[] Zip(string name, byte[] data)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true)) { using var s = z.CreateEntry(name).Open(); s.Write(data); }
        return ms.ToArray();
    }

    [Theory]
    [InlineData("../a.srt")]
    [InlineData("x/../../a.srt")]
    [InlineData("..\\a.srt")]
    [InlineData("/etc/a.srt")]
    [InlineData("C:\\a.srt")]
    public void Unsafe_archive_paths_are_rejected(string name) =>
        Assert.Throws<SubtitleException>(() => SubtitleValidator.Extract(Zip(name, Srt), Film));

    [Fact] public void Damaged_archives_give_a_safe_error()
    {
        var good = Zip("a.srt", Srt);
        foreach (var bad in new[] { good[..(good.Length / 2)], good[..10], new byte[] { (byte)'P', (byte)'K', 3, 4, 0, 0 } })
            Assert.Throws<SubtitleException>(() => SubtitleValidator.Extract(bad, Film));
    }

    [Fact] public void Invalid_content_is_never_installed()
    {
        var video = Path.Combine(_dir, "Film.mkv");
        foreach (var bad in new[] { new SubtitleFile(Encoding.UTF8.GetBytes("MZ not a subtitle"), "srt"), new SubtitleFile(Srt, "mkv") })
            Assert.Throws<SubtitleException>(() => SubtitleInstaller.Save(bad, video, "en"));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact] public void Keys_never_reach_a_preference_backup()
    {
        byte[] Flip(byte[] b) => b.Select(x => (byte)(x ^ 0x5A)).ToArray();     // stand-in for DPAPI
        new SubtitleKeyStore(_dir, Flip, Flip).Set("SubDL", Key);
        var backup = PreferencesBackup.Export(new AppSettings(), "1.0");
        Assert.DoesNotContain(Key, backup);
        Assert.DoesNotContain("apikey", backup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact] public void Redactor_removes_addresses_and_keys()
    {
        var text = Redactor.Clean("GET http://bob:hunter2@tv.example:80/live/bob/hunter2/1.ts?token=abc failed; Authorization: Bearer xyz123 api_key=q9q9");
        foreach (var secret in new[] { "hunter2", "abc", "xyz123", "q9q9" }) Assert.DoesNotContain(secret, text);
        Assert.Contains("tv.example", text);
    }

    private static XmlTvImporter Importer(Handler h) => new(handler: h);
    private static EpgSource Guide(string url) => new() { Location = url };

    [Fact] public async Task Guide_refuses_https_downgrade_across_redirects()
    {
        var h = new Handler(m => m.RequestUri!.Host == "a.example" ? Redirect("https://b.example/g") : Redirect("http://c.example/g"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Importer(h).ReadAsync(Guide("https://a.example/g"), DateTime.MinValue, DateTime.MaxValue, default));
        Assert.Equal(2, h.Seen.Count);
    }
}
