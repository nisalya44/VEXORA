using System.IO;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>The application's one conversion queue, plus how it finds the user's FFmpeg.</summary>
public sealed class ConversionHost
{
    private readonly string _enginePathFile;
    private readonly ProbeCache _probes = new();
    public ConversionQueueService Queue { get; }

    public ConversionHost(string dataDirectory)
    {
        _enginePathFile = Path.Combine(dataDirectory, "ffmpeg-path.txt");
        Queue = new ConversionQueueService(new ConversionQueueStore(dataDirectory), () => Find() is { } f ? _probes.Wrap(f) : null);
    }

    private FfmpegEngine? Find()
    {
        string? saved = null;
        try { if (File.Exists(_enginePathFile)) saved = File.ReadAllText(_enginePathFile).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return FfmpegEngine.Find(new[] { saved, Path.Combine(AppContext.BaseDirectory, "ffmpeg") });
    }

    public async Task<(IConversionEngine? Engine, string Location, IReadOnlyList<ConversionPreset> Presets)> LoadAsync()
    {
        var found = Find();
        if (found == null) return (null, "", Array.Empty<ConversionPreset>());
        var presets = ConversionPresets.Available(await found.GetCapabilitiesAsync(CancellationToken.None));
        return (_probes.Wrap(found), found.Location, presets);
    }

    public void SaveLocation(string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_enginePathFile)!);
        File.WriteAllText(_enginePathFile, folder);
    }
}
