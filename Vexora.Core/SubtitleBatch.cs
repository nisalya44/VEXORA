namespace Vexora.Core;

// Phase 6H: batch subtitle manager. Every codec, container and verification rule stays in SubtitleRules.

/// <summary>Keep, AddShared and RemoveAll apply to the whole batch; Import and Edit only to one file.</summary>
public enum SubtitleBatchOperation { Keep, AddShared, RemoveAll, Import, Edit }

/// <summary>What one file of a batch would get: an edit, nothing (unchanged), or why it cannot be saved.</summary>
public sealed record SubtitleBatchPlan(SubtitleBatchOperation Operation, SubtitleEdit? Edit, string? Problem);

/// <summary>One row of a file's track editor. A null <see cref="Stream"/> is the external file being added.</summary>
public sealed record SubtitleDraft(MediaStreamInfo? Stream, string Language, string Title, bool Default, bool Forced, bool Remove);

/// <summary>One file of a batch subtitle change.</summary>
public sealed class SubtitleBatchItem(string source)
{
    public string Source { get; } = source;
    public SourceProbe? Probe { get; set; }
    /// <summary>Set when the file could not be probed.</summary>
    public string? ProbeError { get; set; }
    /// <summary>This file's own operation; null follows the batch.</summary>
    public SubtitleBatchOperation? Override { get; set; }
    /// <summary>This file's own external subtitle.</summary>
    public ExternalSubtitle? Own { get; set; }
    /// <summary>This file's individually edited tracks. Stream indices belong to this file only.</summary>
    public SubtitleEdit? Edited { get; set; }

    public ConversionPreset? Format => SubtitleRules.FormatFor(Source);
    private static SubtitleEdit Nothing => new(Array.Empty<int>(), Array.Empty<SubtitleTrackChange>(), null);
    private IEnumerable<MediaStreamInfo> Tracks => Probe?.Streams.Where(s => s.Type == MediaStreamType.Subtitle).OrderBy(s => s.Index)
        ?? Enumerable.Empty<MediaStreamInfo>();
    public int TrackCount => Tracks.Count();

    /// <summary>A new default track takes the flag away from the existing ones; everything else on them stays.</summary>
    private SubtitleEdit Adding(ExternalSubtitle file) => SubtitleRules.Build(Probe!, Array.Empty<int>(),
        file.Default ? Tracks.Where(t => t.IsDefault).Select(t => SubtitleRules.Current(t) with { Default = false }) : Enumerable.Empty<SubtitleTrackChange>(), file);

    /// <summary>The edit this file would get, valid or not.</summary>
    public SubtitleEdit Wanted(SubtitleBatchOperation common, ExternalSubtitle? shared)
    {
        if (Probe == null) return Nothing;
        return (Override ?? common) switch
        {
            SubtitleBatchOperation.AddShared when shared != null => Adding(shared),
            SubtitleBatchOperation.Import when Own != null => Adding(Own),
            SubtitleBatchOperation.RemoveAll => new(Tracks.Select(t => t.Index).ToArray(), Array.Empty<SubtitleTrackChange>(), null),
            SubtitleBatchOperation.Edit => Edited ?? Nothing,
            _ => Nothing,
        };
    }

    public SubtitleBatchPlan Plan(SubtitleBatchOperation common, ExternalSubtitle? shared)
    {
        var operation = Override ?? common;
        SubtitleBatchPlan Fail(string why) => new(operation, null, why);
        if (Format is not { } format) return Fail("Subtitle tracks cannot be edited in this file type.");
        if (ProbeError != null) return Fail(ProbeError);
        if (Probe == null) return Fail("Not read yet.");
        if (operation == SubtitleBatchOperation.Keep) return new(operation, null, null);
        if (operation == SubtitleBatchOperation.AddShared && shared == null) return Fail("Choose a shared subtitle file.");
        if (operation == SubtitleBatchOperation.Import && Own == null) return Fail("Choose a subtitle file for this file.");
        var edit = Wanted(common, shared);
        if (edit.Remove.Count == 0 && edit.Changes.Count == 0 && edit.Add == null) return new(operation, null, null);
        var settings = new RemuxSettings { Streams = MetadataRules.Streams(format, Probe).Select(RemuxStreamPick.From).ToArray(), Subtitles = edit };
        return SubtitleRules.Plan(format, settings, Probe).Error is { } bad ? Fail(bad) : new(operation, edit, null);
    }

    /// <summary>The editor rows showing what an edit would leave.</summary>
    public IReadOnlyList<SubtitleDraft> Drafts(SubtitleEdit edit)
    {
        var rows = Tracks.Select(t =>
        {
            var c = edit.Changes.FirstOrDefault(x => x.Index == t.Index) ?? SubtitleRules.Current(t);
            return new SubtitleDraft(t, c.Language, c.Title, c.Default, c.Forced, edit.Remove.Contains(t.Index));
        }).ToList();
        if (edit.Add is { } a) rows.Add(new(null, a.Language, a.Title, a.Default, a.Forced, false));
        return rows;
    }

    /// <summary>Back from editor rows. <paramref name="file"/> is the external file of the new row, if there is one.</summary>
    public SubtitleEdit FromDrafts(IReadOnlyList<SubtitleDraft> rows, ExternalSubtitle? file)
    {
        var added = rows.FirstOrDefault(r => r.Stream == null && !r.Remove);
        return SubtitleRules.Build(Probe!, rows.Where(r => r.Remove && r.Stream != null).Select(r => r.Stream!.Index),
            rows.Where(r => r.Stream != null).Select(r => new SubtitleTrackChange(r.Stream!.Index, r.Language, r.Title, r.Default, r.Forced)),
            added == null || file == null ? null : file with { Language = added.Language, Title = added.Title, Default = added.Default, Forced = added.Forced });
    }
}
