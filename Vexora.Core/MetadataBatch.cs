namespace Vexora.Core;

/// <summary>What one file of a batch would get: the changed fields, fields its format cannot store, or why it cannot be saved.</summary>
public sealed record MetadataBatchPlan(IReadOnlyDictionary<string, string> Edits, IReadOnlyList<string> Skipped, string? Problem);

/// <summary>
/// One file of a batch metadata edit. Field rules stay in <see cref="MetadataRules"/>.
/// In both the batch values and the overrides an empty string means "clear this field".
/// </summary>
public sealed class MetadataBatchItem(string source)
{
    public string Source { get; } = source;
    public SourceProbe? Probe { get; set; }
    /// <summary>Set when the file could not be probed.</summary>
    public string? ProbeError { get; set; }
    /// <summary>This file's own choices. No entry follows the batch; a null value keeps the file's original.</summary>
    public Dictionary<string, string?> Overrides { get; } = new();

    public ConversionPreset? Format => MetadataRules.FormatFor(Source);

    /// <summary>The values the file has now; empty until it has been read.</summary>
    public IReadOnlyDictionary<string, string> Current => Probe == null || Format is not { } f
        ? new Dictionary<string, string>() : MetadataRules.Read(Probe, f.Extension);

    public MetadataBatchPlan Plan(IReadOnlyDictionary<string, string> common)
    {
        var none = new Dictionary<string, string>();
        MetadataBatchPlan Fail(string why) => new(none, Array.Empty<string>(), why);
        if (Format is not { } format) return Fail("Metadata editing is not supported for this file type.");
        if (ProbeError != null) return Fail(ProbeError);
        if (Probe == null) return Fail("Not read yet.");
        if (MetadataRules.WhyNot(format, Probe) is { } blocked) return Fail(blocked);

        var wanted = new Dictionary<string, string>();
        var skipped = new List<string>();
        foreach (var field in MetadataRules.Fields)
        {
            string? value;
            if (Overrides.TryGetValue(field.Key, out var own)) value = own;
            else value = common.GetValueOrDefault(field.Key);
            if (value == null) continue;
            if (MetadataRules.WhyUnsupported(format, field.Key) != null) { skipped.Add(field.Label); continue; }
            wanted[field.Key] = value;
        }
        var edits = MetadataRules.Changes(Current, wanted);
        return new(edits, skipped, edits.Count == 0 ? "Nothing to change." : MetadataRules.Validate(edits, format));
    }
}
