using System.Text.Json;
using Vexora.Core;
using Xunit;

namespace Vexora.Tests;

public class HdrOutputTests
{
    [Fact]
    public void Old_settings_default_to_automatic_with_no_option()
    {
        var s = JsonSerializer.Deserialize<VideoSettings>("{}")!.Sanitize();
        Assert.Equal(VideoSettings.HdrAuto, s.HdrOutput);
        Assert.Empty(s.HdrStartupArguments());
    }

    [Fact]
    public void Force_sdr_survives_saving_and_only_asks_for_never()
    {
        var saved = JsonSerializer.Serialize(new VideoSettings { HdrOutput = VideoSettings.HdrForceSdr });
        var s = JsonSerializer.Deserialize<VideoSettings>(saved)!.Sanitize();
        Assert.Equal("--d3d11-hdr-mode=never", Assert.Single(s.HdrStartupArguments()));
    }

    [Theory]
    [InlineData("generate")]
    [InlineData("always")]
    [InlineData("")]
    public void Other_values_fall_back_to_automatic(string value) =>
        Assert.Equal(VideoSettings.HdrAuto, new VideoSettings { HdrOutput = value }.Sanitize().HdrOutput);
}
