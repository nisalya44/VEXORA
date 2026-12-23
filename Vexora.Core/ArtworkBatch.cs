namespace Vexora.Core;

public enum ArtworkBatchOperation { Keep, Add, Replace, Remove }

/// <summary>A chosen image with the format and hash it had when it was picked.</summary>
public sealed record ArtworkChoice(string Path, ArtworkImage Info);

/// <summary>What one file of a batch would get: a change to save, nothing (keep), or why it cannot be saved.</summary>
public sealed record ArtworkBatchPlan(ArtworkBatchOperation Operation, ArtworkEdit? Edit, string? Problem);

/// <summary>One file of a batch artwork change. Format and safety rules stay in <see cref="ArtworkRules"/>.</summary>
public sealed class ArtworkBatchItem(string source)
{
    public string Source { get; } = source;
    public SourceProbe? Probe { get; set; }
    /// <summary>Set when the file could not be probed.</summary>
    public string? ProbeError { get; set; }
    /// <summary>This file's own operation; null follows the batch.</summary>
    public ArtworkBatchOperation? Override { get; set; }
    /// <summary>This file's own image; null uses the shared one.</summary>
    public ArtworkChoice? OwnImage { get; set; }
    /// <summary>Stream index of the picture to replace or remove. Needed only when there are several.</summary>
    public int? Target { get; set; }

    public ConversionPreset? Format => ArtworkRules.FormatFor(Source);
    public IReadOnlyList<MediaStreamInfo> Pictures => Probe == null ? Array.Empty<MediaStreamInfo>() : ArtworkRules.Pictures(Probe);
    /// <summary>The chosen picture, or the only one. Never guesses between several.</summary>
    public int? SelectedPicture => Target ?? (Pictures.Count == 1 ? Pictures[0].Index : null);

    public ArtworkBatchPlan Plan(ArtworkBatchOperation common, ArtworkChoice? shared)
    {
        var operation = Override ?? common;
        ArtworkBatchPlan Fail(string why) => new(operation, null, why);
        if (Format is not { } format) return Fail("Artwork is not supported for this file type.");
        if (ProbeError != null) return Fail(ProbeError);
        if (Probe == null) return Fail("Not read yet.");
        if (operation == ArtworkBatchOperation.Keep) return new(operation, null, null);

        var action = operation switch
        {
            ArtworkBatchOperation.Add => ArtworkAction.Add,
            ArtworkBatchOperation.Replace => ArtworkAction.Replace,
            _ => ArtworkAction.Remove,
        };
        int? target = null;
        if (action != ArtworkAction.Add)
        {
            if (Pictures.Count == 0) return Fail("This file has no artwork.");
            target = SelectedPicture;
            if (target == null) return Fail($"This file has {Pictures.Count} pictures. Choose one under Selected file.");
        }
        if (ArtworkRules.WhyNot(format, Probe, action, target) is { } why) return Fail(why);
        if (action == ArtworkAction.Remove) return new(operation, new ArtworkEdit(action, target), null);

        if ((OwnImage ?? shared) is not { } image) return Fail("Choose an image.");
        return new(operation, new ArtworkEdit(action, target, image.Path, image.Info.Sha256, image.Info.Png), null);
    }
}
