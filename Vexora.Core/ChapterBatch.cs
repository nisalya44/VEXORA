namespace Vexora.Core;

/// <summary>Keep, Replace and Remove apply to the whole batch; Edit and Import only to one file.</summary>
public enum ChapterBatchOperation { Keep, Replace, Remove, Edit, Import }

/// <summary>What one file of a batch would get: chapters to write, nothing (unchanged), or why it cannot be saved.</summary>
public sealed record ChapterBatchPlan(ChapterBatchOperation Operation, IReadOnlyList<MediaChapter>? Wanted, string? Problem);

/// <summary>One file of a batch chapter change. Chapter and format rules stay in <see cref="ChapterEditRules"/>.</summary>
public sealed class ChapterBatchItem(string source)
{
    public const long MaxImportBytes = 1024 * 1024;

    public string Source { get; } = source;
    public SourceProbe? Probe { get; set; }
    /// <summary>Set when the file could not be probed.</summary>
    public string? ProbeError { get; set; }
    /// <summary>This file's own operation; null follows the batch.</summary>
    public ChapterBatchOperation? Override { get; set; }
    /// <summary>This file's individually edited list.</summary>
    public IReadOnlyList<MediaChapter>? Edited { get; set; }
    /// <summary>This file's own imported list.</summary>
    public IReadOnlyList<MediaChapter>? Imported { get; set; }

    public ConversionPreset? Format => ChapterEditRules.FormatFor(Source);
    public long? DurationNs => Probe == null ? null : ChapterEditRules.DurationNs(Probe);
    public IReadOnlyList<MediaChapter> Original => Probe?.Chapters ?? Array.Empty<MediaChapter>();

    /// <summary>The chapters this file would end up with, valid or not. Nothing is ever shortened, stretched or shifted.</summary>
    public IReadOnlyList<MediaChapter> Result(ChapterBatchOperation common, IReadOnlyList<MediaChapter>? shared) => (Override ?? common) switch
    {
        ChapterBatchOperation.Replace => shared ?? Original,
        ChapterBatchOperation.Remove => Array.Empty<MediaChapter>(),
        ChapterBatchOperation.Edit => Edited ?? Original,
        ChapterBatchOperation.Import => Imported ?? Original,
        _ => Original,
    };

    public ChapterBatchPlan Plan(ChapterBatchOperation common, IReadOnlyList<MediaChapter>? shared)
    {
        var operation = Override ?? common;
        ChapterBatchPlan Fail(string why) => new(operation, null, why);
        if (Format is not { } format) return Fail("Chapters cannot be edited in this file type.");
        if (ProbeError != null) return Fail(ProbeError);
        if (Probe == null) return Fail("Not read yet.");
        if (operation == ChapterBatchOperation.Keep) return new(operation, null, null);
        if (operation == ChapterBatchOperation.Replace && shared == null) return Fail("Import a shared FFmetadata file.");
        if (operation == ChapterBatchOperation.Import && Imported == null) return Fail("Import an FFmetadata file for this file.");
        if (DurationNs is not { } duration) return Fail("The duration of this file is unknown, so chapters cannot be checked.");
        if (MetadataRules.WhyNot(format, Probe) is { } blocked) return Fail(blocked);

        var wanted = ChapterEditRules.Named(Result(common, shared));
        if (wanted.SequenceEqual(ChapterEditRules.Named(Original))) return new(operation, null, null);
        return ChapterEditRules.Validate(wanted, duration, format) is { } bad ? Fail(bad) : new(operation, wanted, null);
    }

    /// <summary>Reads an FFmetadata file. Only its structure is checked here; each file checks it against its own length.</summary>
    public static (IReadOnlyList<MediaChapter>? Chapters, string? Error) Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxImportBytes) return (null, "That file is too large for a chapter list.");
            var (chapters, error) = ChapterEditRules.Parse(File.ReadAllText(path));
            error ??= ChapterEditRules.Validate(chapters!, null);
            return error == null ? (chapters, null) : (null, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, ex.Message); }
    }
}
