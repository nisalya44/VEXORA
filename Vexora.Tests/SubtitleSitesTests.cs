using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class SubtitleSitesTests
{
    [Fact]
    public void EverySiteGetsASafeHttpsSearchAddress()
    {
        foreach (var (_, template) in SubtitleSites.All)
        {
            var url = SubtitleSites.SearchUrl(template, "Tom & Jerry?");
            Assert.StartsWith("https://", url);
            Assert.Contains("Tom%20%26%20Jerry%3F", url);
        }
    }
}
