using System.Text.Json;
using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class MediaSourceTests
{
    [Theory]
    [InlineData("http://example.com/a.mp4")]
    [InlineData("https://example.com:8443/live/index.m3u8?token=a%20b&x=1")]
    [InlineData("rtsp://user:pw@192.168.1.10:554/stream1")]
    [InlineData("HTTPS://Example.com/A")]
    public void SupportedAddressesAreKeptExactly(string s)
    {
        Assert.True(MediaSource.TryParse("  " + s + " ", out var url, out _));
        Assert.Equal(s, url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("example.com/a.mp4")]
    [InlineData("C:\\Videos\\a.mp4")]
    [InlineData("file:///C:/a.mp4")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/plain,hi")]
    [InlineData("ftp://example.com/a.mp4")]
    [InlineData("udp://@:1234")]
    [InlineData("rtp://239.0.0.1:5004")]
    [InlineData("rtsps://example.com/s")]
    [InlineData("http://")]
    [InlineData("http://exa mple.com/")]
    [InlineData("http://example.com:99999/")]
    public void UnsupportedOrMalformedAddressesAreRejectedWithAReason(string s)
    {
        Assert.False(MediaSource.TryParse(s, out var url, out var error));
        Assert.Equal("", url);
        Assert.True(error.Length > 0);
        Assert.False(MediaSource.IsNetwork(s));
    }

    [Fact] public void LocalPathsIgnoreCase() => Assert.True(MediaSource.Same("C:\\Videos\\A.mp4", "c:\\videos\\a.MP4"));

    [Fact] public void StreamIdentityNormalisesOnlySchemeHostAndDefaultPort()
    {
        Assert.True(MediaSource.Same("HTTP://Example.com:80/a?x=1", "http://example.com/a?x=1"));
        Assert.True(MediaSource.Same("http://example.com", "http://example.com/"));
        Assert.False(MediaSource.Same("http://example.com/a?x=1", "http://example.com/a?x=2"));
        Assert.False(MediaSource.Same("http://example.com/A", "http://example.com/a"));
        Assert.False(MediaSource.Same("http://example.com:8080/a", "http://example.com/a"));
        Assert.False(MediaSource.Same("http://u1@example.com/a", "http://u2@example.com/a"));
        Assert.Equal(1, new[] { "http://example.com/a", "HTTP://EXAMPLE.COM:80/a" }.Distinct(MediaSource.Comparer).Count());
    }

    [Fact] public void NamesAndSafeLocationsHideCredentialsAndTokens()
    {
        const string url = "https://bob:hunter2@example.com/tv/news%20live.m3u8?token=SECRET";
        var item = new MediaItem(url);
        Assert.True(item.IsNetwork);
        Assert.Equal("news live.m3u8 (example.com)", item.Name);
        Assert.Equal("HTTPS", item.Kind);
        Assert.Equal("https://example.com/tv/news%20live.m3u8?…", item.Location);
        Assert.Equal("My channel", new MediaItem(url, "My channel").Name);
    }

    [Fact] public void StreamsAreNeverCountedAsPlayedLibraryFiles()
    {
        var map = LibraryViewBuilder.PlayedFrom(new[] { new RecentEntry { Path = "http://example.com/a.mp4", LastOpened = DateTime.Now } });
        Assert.Empty(map);
    }
}

public class NetworkPlaylistTests
{
    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "vexora-m3u");

    [Fact] public void MixedPlaylistRoundTripsWithTitles()
    {
        var local = Path.GetFullPath(Path.Combine(Dir, "a.mp4"));
        var written = new[] { new M3uEntry(local, null), new M3uEntry("https://example.com/s.m3u8?k=1&j=2", "News, HD"), new M3uEntry("rtsp://10.0.0.2:8554/cam", null) };
        var read = M3u.ParseEntries(M3u.Write(written), Dir);
        Assert.Equal(written.Select(e => e.Source), read.Select(e => e.Source));
        Assert.Equal("News, HD", read[1].Title);
    }

    [Fact] public void RelativePathsAndFileUrisStillResolve()
    {
        var full = Path.GetFullPath(Path.Combine(Dir, "b.mp3"));
        var read = M3u.Parse("#EXTM3U\r\nsub/c.mp3\r\n" + new Uri(full).AbsoluteUri + "\r\n", Dir);
        Assert.Equal(new[] { Path.GetFullPath(Path.Combine(Dir, "sub/c.mp3")), full }, read);
    }

    [Fact] public void UnsupportedEntriesAreSkippedAndDoNotLeakTheirTitle()
    {
        var read = M3u.ParseEntries("#EXTINF:-1,Bad\nftp://x/a\njavascript:alert(1)\nrtsps://x/y\nudp://@:1234\nhttp://\nhttp://ok.example/a\n", Dir);
        Assert.Equal("http://ok.example/a", Assert.Single(read).Source);
        Assert.Null(read[0].Title);
    }

    [Fact] public void QuotedAttributesDoNotBreakTitles() =>
        Assert.Equal("Channel 1", M3u.ParseEntries("#EXTINF:-1 group-title=\"a,b\",Channel 1\nhttp://x.example/1\n", Dir)[0].Title);

    [Fact] public void OldPlaylistJsonStillLoadsAndTitlesPersist()
    {
        var old = JsonSerializer.Deserialize<PlaylistData>("{\"Id\":\"1\",\"Name\":\"n\",\"Paths\":[\"C:\\\\a.mp4\"]}")!;
        Assert.Null(old.Titles);
        old.Paths.Add("http://x.example/1");
        old.Titles = new() { ["http://x.example/1"] = "One" };
        var back = JsonSerializer.Deserialize<PlaylistData>(JsonSerializer.Serialize(old))!;
        Assert.Equal(old.Paths, back.Paths);
        Assert.Equal("One", back.Titles!["http://x.example/1"]);
    }
}

public class StreamTrackerTests
{
    private static StreamTracker Started() { var t = new StreamTracker(); t.Start(0); return t; }

    [Fact] public void ConnectingUntilTheEngineSaysPlaying()
    {
        var t = Started();
        t.OnBuffering(0);
        Assert.Equal(StreamState.Connecting, t.State);
        t.OnPlaying(); t.OnBuffering(40);
        Assert.Equal(StreamState.Buffering, t.State);
        t.OnBuffering(100);
        Assert.Equal(StreamState.Playing, t.State);
        t.OnPaused(); t.OnBuffering(50);
        Assert.Equal(StreamState.Paused, t.State);
    }

    [Fact] public void SilentServerTimesOutOnceAndIsNotRetried()
    {
        var t = Started();
        Assert.False(t.CheckTimeout(StreamTracker.ConnectTimeoutMs - 1));
        Assert.True(t.CheckTimeout(StreamTracker.ConnectTimeoutMs));
        Assert.False(t.CheckTimeout(StreamTracker.ConnectTimeoutMs * 2));
        t.OnPlaying();
        Assert.Equal(StreamState.Failed, t.State);
    }

    [Fact] public void FailureAndStopNeverLookLikePlaying()
    {
        var t = Started(); t.OnFailed(); t.OnPlaying();
        Assert.Equal(StreamState.Failed, t.State);
        t = Started(); t.Stop(); t.OnFailed(); t.OnPlaying();
        Assert.Equal(StreamState.Stopped, t.State);
    }

    [Theory]
    [InlineData(0, 0, StreamEnd.NeverStarted)]
    [InlineData(10_000, 60_000, StreamEnd.Dropped)]
    [InlineData(59_000, 60_000, StreamEnd.Finished)]
    [InlineData(90_000, 0, StreamEnd.Finished)]          // live: unknown length
    public void EndsAreClassified(long time, long length, StreamEnd expected)
    {
        var t = Started(); t.OnPlaying(); t.Progress(time, length);
        Assert.Equal(expected, t.OnEnded());
    }

    [Fact] public void SeekingNeedsAKnownLengthAndASeekableEngine()
    {
        Assert.False(StreamTracker.CanSeek(0, true));
        Assert.False(StreamTracker.CanSeek(60_000, false));
        Assert.True(StreamTracker.CanSeek(60_000, true));
    }
}
