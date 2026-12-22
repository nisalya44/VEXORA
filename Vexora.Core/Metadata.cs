using System.Text.RegularExpressions;
namespace Vexora.Core;

public sealed record MetadataField(string Key, string Label);

/// <summary>A validated tag edit: the container's extension and the changed fields. An empty value removes the tag.</summary>
public sealed record TagPlan(string Extension, IReadOnlyDictionary<string, string> Edits);

/// <summary>
/// Rules of the metadata editor. A tag edit is a stream copy of every stream into the same container,
/// so it runs through the remux pipeline and the conversion queue.
/// </summary>
public static class MetadataRules
{
    public const string IdPrefix = "remux-tags-";

    public static readonly IReadOnlyList<MetadataField> Fields = new MetadataField[]
    {
        new("title", "Title"), new("artist", "Artist"), new("album", "Album"), new("album_artist", "Album artist"),
        new("genre", "Genre"), new("date", "Year / date"), new("track", "Track number"), new("comment", "Comment"),
    };

    private static ConversionPreset Format(string ext, string muxer) =>
        new(IdPrefix + ext, $"Metadata ({ext.ToUpperInvariant()})", "." + ext, muxer, false, false, Array.Empty<string>(), Array.Empty<string>());

    public static readonly IReadOnlyList<ConversionPreset> Formats = new[]
    {
        Format("mp4", "mp4"), Format("m4v", "mp4"), Format("m4a", "ipod"), Format("m4b", "ipod"), Format("mov", "mov"),
        Format("mkv", "matroska"), Format("mka", "matroska"), Format("webm", "webm"), Format("mp3", "mp3"),
        Format("flac", "flac"), Format("ogg", "ogg"), Format("oga", "ogg"), Format("opus", "opus"), Format("wav", "wav"),
    };

    public static bool IsTagPreset(ConversionPreset p) => p.Id.StartsWith(IdPrefix, StringComparison.Ordinal);

    public static ConversionPreset? FormatFor(string path) =>
        Formats.FirstOrDefault(p => p.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>Why this container cannot store a field, or null when it can.</summary>
    public static string? WhyUnsupported(ConversionPreset p, string key) =>
        p.Muxer == "mov" && key is "album_artist" or "track" || p.Muxer == "wav" && key == "album_artist"
            ? $"{p.Extension.TrimStart('.').ToUpperInvariant()} files cannot store this field." : null;

    // Ogg keeps its tags on the audio stream, not on the file.
    public static bool TagsOnStream(string extension) => extension is ".ogg" or ".oga" or ".opus";

    /// <summary>Other names a field may already be stored under.</summary>
    private static string[] Names(string key) => key switch
    {
        "date" => new[] { "date", "year", "DATE_RELEASED" },
        "track" => new[] { "track", "tracknumber", "PART_NUMBER" },
        _ => new[] { key },
    };

    private static IReadOnlyDictionary<string, string> AllTags(SourceProbe s, string extension)
    {
        var all = new Dictionary<string, string>(s.Tags, StringComparer.OrdinalIgnoreCase);
        if (TagsOnStream(extension) && s.Streams.FirstOrDefault(x => x.Type == MediaStreamType.Audio) is { } audio)
            foreach (var t in audio.Tags) all[t.Key] = t.Value;
        return all;
    }

    public static string Normalize(string? value) => (value ?? "").Replace("\r\n", "\n");

    /// <summary>Every editable field with its current value, empty when the file has none.</summary>
    public static IReadOnlyDictionary<string, string> Read(SourceProbe source, string extension)
    {
        var tags = AllTags(source, extension.ToLowerInvariant());
        return Fields.ToDictionary(f => f.Key, f => Normalize(Names(f.Key)
            .Select(n => tags.TryGetValue(n, out var v) ? v : null).FirstOrDefault(v => v != null)));
    }

    /// <summary>Only the fields the user actually changed.</summary>
    public static Dictionary<string, string> Changes(IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> wanted) =>
        wanted.Where(w => Normalize(w.Value) != current.GetValueOrDefault(w.Key, "")).ToDictionary(w => w.Key, w => Normalize(w.Value));

    public static string? Validate(IReadOnlyDictionary<string, string> edits, ConversionPreset p)
    {
        if (!IsTagPreset(p)) return "That format cannot be edited.";
        if (edits.Count == 0) return "Change at least one field.";
        foreach (var (key, value) in edits)
        {
            if (Fields.FirstOrDefault(f => f.Key == key) is not { } field) return $"\"{key}\" is not an editable field.";
            if (value == null || value.Contains('\0') || value.Length > 2000) return $"{field.Label} is not valid (at most 2000 characters).";
            if (value.Length == 0) continue;
            if (WhyUnsupported(p, key) is { } why) return $"{field.Label}: {why}";
            if (key == "track" && !Regex.IsMatch(value, @"\A[0-9]{1,4}(/[0-9]{1,4})?\z")) return "Track number must look like 3 or 3/12.";
            if (key == "date" && !Regex.IsMatch(value, @"\A[0-9]{4}(-(0[1-9]|1[0-2])(-(0[1-9]|[12][0-9]|3[01]))?)?\z"))
                return "Year / date must look like 2024, 2024-05 or 2024-05-31.";
        }
        return null;
    }

    // MP4 and MOV keep chapters in an extra data track, which FFmpeg writes again from the chapter list.
    private static bool ChapterTrack(MediaStreamInfo s, SourceProbe source, ConversionPreset p) =>
        s.Type == MediaStreamType.Data && s.Codec == "bin_data" && source.ChapterCount > 0 && p.Muxer is "mp4" or "mov" or "ipod";

    /// <summary>The streams to copy: all of them.</summary>
    public static IReadOnlyList<MediaStreamInfo> Streams(ConversionPreset p, SourceProbe source) =>
        source.Streams.Where(s => !ChapterTrack(s, source, p)).OrderBy(s => s.Index).ToList();

    /// <summary>Why saving would lose part of the file, or null when everything can be copied.</summary>
    public static string? WhyNot(ConversionPreset p, SourceProbe source)
    {
        foreach (var s in Streams(p, source))
        {
            if (s.Type == MediaStreamType.Data) return $"Stream {s.Index} is a data track ({s.Codec}) that cannot be preserved, so this file is not edited.";
            if (s.IsAttachedPicture && TagsOnStream(p.Extension)) return "FFmpeg cannot write cover art back into Ogg/Opus, so editing would lose it.";
            if (s.IsAttachedPicture && p.Muxer is "matroska" or "webm" && s.Codec is not ("mjpeg" or "png"))
                return $"The {s.Codec} cover art cannot be preserved, so this file is not edited.";
        }
        return null;
    }

    public static (RemuxPlan? Plan, string? Error) Plan(ConversionPreset p, RemuxSettings s, SourceProbe source)
    {
        if (s.TagEdits == null) return (null, "There are no metadata changes.");
        if (Validate(s.TagEdits, p) is { } bad) return (null, bad);
        if (WhyNot(p, source) is { } why) return (null, why);
        var streams = Streams(p, source);
        if (!s.Streams.SequenceEqual(streams.Select(RemuxStreamPick.From))) return (null, "The file changed since it was opened. Load it again.");
        return (new RemuxPlan(streams, true, true) { Edit = new TagPlan(p.Extension, s.TagEdits) }, null);
    }

    /// <summary>Compares the real output with the source. An error means the output must be thrown away.</summary>
    public static (string? Error, IReadOnlyList<string> Notes) Verify(ConversionPreset p, TagPlan edit, SourceProbe source, SourceProbe output)
    {
        var notes = new List<string>();
        var want = Streams(p, source);
        var got = Streams(p, output);
        foreach (var type in Enum.GetValues<MediaStreamType>())
        {
            var w = want.Where(s => s.Type == type).ToList();
            var h = got.Where(s => s.Type == type).ToList();
            if (!w.Select(s => s.Codec).SequenceEqual(h.Select(s => s.Codec))) return ($"The output did not keep every {type} stream.", notes);
            for (int i = 0; i < w.Count; i++)
                if (w[i].Language != h[i].Language || w[i].IsDefault != h[i].IsDefault || w[i].IsForced != h[i].IsForced
                    || !TagsOnStream(edit.Extension) && w[i].Title != h[i].Title)
                    notes.Add($"Stream {w[i].Index}: language, title or flags differ from the source.");
        }
        if (output.ChapterCount != source.ChapterCount) return ($"The output kept {output.ChapterCount} of {source.ChapterCount} chapters.", notes);
        if (source.Seconds is { } all && (output.Seconds is not { } length || Math.Abs(length - all) > Math.Max(2, all * 0.02)))
            return ("The output duration does not match the source.", notes);

        var before = Read(source, edit.Extension);
        var after = Read(output, edit.Extension);
        foreach (var f in Fields)
        {
            if (edit.Edits.TryGetValue(f.Key, out var wanted))
            {
                if (after[f.Key] != wanted) return ($"{f.Label} was not written correctly.", notes);
            }
            else if (before[f.Key] != after[f.Key]) return ($"{f.Label} would have been changed or lost.", notes);
        }

        // Tags the editor does not show are copied too; say so when the container dropped one.
        var skip = Fields.SelectMany(f => Names(f.Key))
            .Concat(new[] { "encoder", "major_brand", "minor_version", "compatible_brands", "DURATION" })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var made = AllTags(output, edit.Extension);
        var lost = AllTags(source, edit.Extension).Where(t => !skip.Contains(t.Key) && !(made.TryGetValue(t.Key, out var v) && v == t.Value))
            .Select(t => t.Key).ToList();
        if (lost.Count > 0) notes.Add("Other tags not kept: " + string.Join(", ", lost) + ".");
        return (null, notes);
    }
}
