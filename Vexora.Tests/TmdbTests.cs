using System.Net;
using Vexora.Infrastructure;
using Xunit;
namespace Vexora.Tests;

public class TmdbTests
{
    private sealed class Fake(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }

    [Fact] public async Task Search_parses_results()
    {
        var found = await new TmdbClient("t", new Fake(HttpStatusCode.OK, """{"results":[{"id":5,"title":"Heat","release_date":"1995-12-15","poster_path":null}]}""")).Search("Heat", false, 1995);
        Assert.Equal("Heat", Assert.Single(found).Title);
    }

    [Theory] [InlineData(HttpStatusCode.Unauthorized, "")] [InlineData(HttpStatusCode.OK, "nonsense")] [InlineData(HttpStatusCode.Found, "")]
    public async Task Failures_are_safe(HttpStatusCode code, string body)
        => await Assert.ThrowsAsync<TmdbException>(() => new TmdbClient("secret", new Fake(code, body)).Search("x", true, null));

    [Fact] public void Matches_persist_and_clear()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var store = new OnlineMatchStore(dir);
        store.Set("a", new OnlineMatch(1, false, "A", "", "", null));
        Assert.Equal(1, new OnlineMatchStore(dir).Load()["A"].Id);
        store.Set("a", null);
        Assert.Empty(store.Load());
    }
}
