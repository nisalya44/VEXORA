using Vexora.Core;
using Xunit;
namespace Vexora.Tests;

public class LogoTintTests
{
    [Fact]
    public void OrangeBecomesTheAccentAndKeepsAlpha()
    {
        var p = new byte[] { 0x16, 0x73, 0xF9, 200 };   // BGRA orange
        LogoTint.Apply(p, 0x3B, 0x82, 0xF6);
        Assert.True(p[0] > p[2]);                        // now blue
        Assert.Equal((byte)200, p[3]);
    }

    [Fact]
    public void WhiteAndBlackStayAsTheyAre()
    {
        var p = new byte[] { 255, 255, 255, 255, 0, 0, 0, 255 };
        LogoTint.Apply(p, 0x22, 0xC5, 0x5E);
        Assert.Equal(new byte[] { 255, 255, 255, 255, 0, 0, 0, 255 }, p);
    }
}
