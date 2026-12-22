namespace Vexora.Core;

/// <summary>One source of a batch: its own probe and, when the user changed the ticks, its own selection.</summary>
public sealed class RemuxBatchItem(string source)
{
    public string Source { get; } = source;
    public SourceProbe? Probe { get; set; }
    /// <summary>Set when the file could not be probed.</summary>
    public string? ProbeError { get; set; }
    /// <summary>Absolute stream indices chosen by hand; null means the recommended set for the container.</summary>
    public HashSet<int>? Custom { get; set; }

    public IReadOnlyList<MediaStreamInfo> Selection(ConversionPreset container) =>
        Probe == null ? Array.Empty<MediaStreamInfo>()
        : Custom == null ? RemuxRules.Recommended(container, Probe)
        : Probe.Streams.Where(s => Custom.Contains(s.Index)).OrderBy(s => s.Index).ToList();

    /// <summary>Why this file cannot be queued for the container, or null when it can.</summary>
    public string? Problem(ConversionPreset container)
    {
        if (ProbeError != null) return ProbeError;
        if (Probe == null) return "Not analysed yet.";
        var streams = Selection(container);
        if (streams.Count == 0)
            return Custom == null ? $"No stream can be copied into {container.Name}." : "No stream selected.";
        if (streams.Select(s => RemuxRules.WhyNot(container, s)).FirstOrDefault(w => w != null) is { } why) return why;
        // A subtitle file takes one stream each, so several selected streams become several jobs.
        if (RemuxRules.IsSubtitleFile(container)) return null;
        return RemuxRules.Validate(new RemuxSettings { Streams = streams.Select(RemuxStreamPick.From).ToArray() }, container);
    }
}
