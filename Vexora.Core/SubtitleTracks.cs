using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace Vexora.Core;

// Phase 6G: embedded subtitle track manager. A stream copy into the same container, run by the remux pipeline.

/// <summary>What one existing subtitle track should look like afterwards.</summary>
public sealed record SubtitleTrackChange(int Index, string Language, string Title, bool Default, bool Forced);

/// <summary>An external subtitle file to embed. Size and hash detect a file that changed after it was chosen.</summary>
public sealed record ExternalSubtitle(string Path, long Size, string Sha256, string Codec, string Language, string Title, bool Default, bool Forced);

/// <summary>Removed absolute stream indices, changed tracks and at most one new file.</summary>
public sealed record SubtitleEdit(IReadOnlyList<int> Remove, IReadOnlyList<SubtitleTrackChange> Changes, ExternalSubtitle? Add);

/// <summary>A validated edit. <see cref="MediaStreamInfo.Index"/> -1 in the plan's streams is the new track.</summary>
public sealed record SubtitlePlan(string Extension, SubtitleEdit Edit);

public static class SubtitleRules
{
    public const string IdPrefix = "remux-subs-";
    public const int NewIndex = -1, MaxTitle = 255;
    public const long MaxFileBytes = 20 * 1024 * 1024;

    // Only containers covered by an integration test. TS is left out: it cannot keep these flags.
    public static readonly IReadOnlyList<ConversionPreset> Formats = MetadataRules.Formats
        .Where(f => f.Extension is ".mkv" or ".mp4" or ".m4v" or ".mov" or ".webm")
        .Select(f => f with { Id = IdPrefix + f.Extension[1..], Name = $"Subtitle tracks ({f.Extension[1..].ToUpperInvariant()})" })
        .ToList();

    public static readonly IReadOnlyList<string> FileExtensions = new[] { ".srt", ".ass", ".ssa", ".vtt" };

    public static bool IsSubtitlePreset(ConversionPreset p) => p.Id.StartsWith(IdPrefix, StringComparison.Ordinal);
    public static ConversionPreset? FormatFor(string path) =>
        Formats.FirstOrDefault(p => p.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
    public static string Supported => string.Join(", ", Formats.Select(f => f.Extension));

    private static bool Mp4Family(ConversionPreset p) => p.Muxer is "mp4" or "mov";
    public static bool CanStoreTitle(ConversionPreset p) => !Mp4Family(p);
    public static bool CanStoreForced(ConversionPreset p) => p.Muxer != "mov";

    /// <summary>The demuxer used to read an external file.</summary>
    public static string Demuxer(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".srt" => "srt", ".vtt" => "webvtt", _ => "ass",
    };

    /// <summary>Why this container cannot take a subtitle codec by stream copy, or null. Same policy as Remux / Export.</summary>
    public static string? WhyNot(ConversionPreset p, string codec, int index = NewIndex)
    {
        var container = RemuxRules.Containers.First(c => c.Muxer == p.Muxer);
        if (RemuxRules.WhyNot(container, new MediaStreamInfo(index, MediaStreamType.Subtitle, codec)) == null) return null;
        var name = p.Extension[1..].ToUpperInvariant();
        var takes = p.Muxer switch
        {
            "matroska" => "SRT, ASS/SSA, WebVTT and picture subtitles", "webm" => "WebVTT only", _ => "MP4 timed text (mov_text) only",
        };
        return (index < 0 ? $"A {codec} subtitle" : $"Stream {index} ({codec})") + $" cannot be copied into {name}, which takes {takes}. VEXORA never converts subtitles.";
    }

    // ---- input checks ----

    public static string? CheckLanguage(string language) =>
        language.Length == 0 || Regex.IsMatch(language, @"\A[a-z]{3}\z") ? null
        : "Language must be a three-letter ISO 639-2 code such as eng, sin or tam, or empty.";

    public static string? CheckTitle(string title) =>
        title.Length > MaxTitle || title.Any(char.IsControl) ? $"The title must be one line of at most {MaxTitle} characters." : null;

    // ---- external file ----

    private static bool ValidText(byte[] data)
    {
        // FFmpeg recognises a UTF-16 byte order mark itself. Anything else must be UTF-8, or the text would be garbled.
        if (data.Length >= 2 && (data[0] == 0xFF && data[1] == 0xFE || data[0] == 0xFE && data[1] == 0xFF)) return true;
        try { _ = new UTF8Encoding(false, true).GetString(data); return !data.Contains((byte)0); }
        catch (DecoderFallbackException) { return false; }
    }

    public static (byte[]? Data, string? Error) ReadFile(string path)
    {
        try
        {
            if (!FileExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                return (null, "Choose an .srt, .ass, .ssa or .vtt file.");
            var file = new FileInfo(path);
            if (!file.Exists) return (null, "The subtitle file was not found.");
            if (file.Length == 0) return (null, "The subtitle file is empty.");
            if (file.Length > MaxFileBytes) return (null, "The subtitle file is larger than 20 MB.");
            var data = File.ReadAllBytes(path);
            return ValidText(data) ? (data, null) : (null, "The subtitle file is not UTF-8 text. Save it as UTF-8 first.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "The subtitle file could not be read: " + ex.Message);
        }
    }

    /// <summary>Why a text subtitle file cannot be read as UTF-8/UTF-16, or null.</summary>
    public static string? TextProblem(string path)
    {
        if (new FileInfo(path).Length > MaxFileBytes) return "The subtitle file is larger than 20 MB.";
        return ValidText(File.ReadAllBytes(path)) ? null : "The subtitle file is not UTF-8 text. Save it as UTF-8 first.";
    }

    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>Null when the queued file is still the one that was chosen.</summary>
    public static string? Changed(ExternalSubtitle s)
    {
        var (data, error) = ReadFile(s.Path);
        if (data == null) return error;
        return data.Length == s.Size && Hash(data) == s.Sha256 ? null : "The subtitle file changed since it was chosen. Add it again.";
    }

    /// <summary>Reads and probes a file: its real format has to match its extension and it needs at least one cue.</summary>
    public static async Task<(ExternalSubtitle? File, string? Error)> InspectAsync(IConversionEngine engine, string path, CancellationToken ct)
    {
        var (data, error) = ReadFile(path);
        if (data == null) return (null, error);
        var full = Path.GetFullPath(path);
        var probe = await engine.ProbeAsync(full, ct).ConfigureAwait(false);
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (probe == null || probe.Streams.Count != 1 || probe.Streams[0].Type != MediaStreamType.Subtitle)
            return (null, "The file could not be read as a subtitle.");
        var codec = probe.Streams[0].Codec;
        bool matches = ext switch { ".srt" => codec == "subrip", ".vtt" => codec == "webvtt", _ => codec is "ass" or "ssa" };
        if (!matches) return (null, $"The file is named {ext} but contains {codec}.");
        if ((await engine.FrameTimesAsync(full, probe, probe.Streams[0].Index, 0, double.MaxValue, ct).ConfigureAwait(false)).Count == 0)
            return (null, "The subtitle file has no readable entries.");
        return (new ExternalSubtitle(full, data.Length, Hash(data), codec, "", "", false, false), null);
    }

    // ---- building and validating an edit ----

    public static SubtitleTrackChange Current(MediaStreamInfo s) => new(s.Index, s.Language ?? "", s.Title ?? "", s.IsDefault, s.IsForced);

    /// <summary>Keeps only real differences from the file.</summary>
    public static SubtitleEdit Build(SourceProbe source, IEnumerable<int> remove, IEnumerable<SubtitleTrackChange> wanted, ExternalSubtitle? add)
    {
        var gone = remove.Distinct().Order().ToArray();
        var changes = wanted.Where(w => !gone.Contains(w.Index)
            && source.Streams.FirstOrDefault(s => s.Index == w.Index) is { } now && Current(now) != w).OrderBy(w => w.Index).ToArray();
        return new(gone, changes, add);
    }

    public static bool Same(SubtitleEdit a, SubtitleEdit b) =>
        a.Remove.SequenceEqual(b.Remove) && a.Changes.SequenceEqual(b.Changes) && a.Add == b.Add;

    /// <summary>Checks that need only the job, not the file.</summary>
    public static string? Validate(SubtitleEdit e, ConversionPreset p)
    {
        if (!IsSubtitlePreset(p)) return "Subtitle tracks cannot be edited in this format.";
        if (e.Remove == null || e.Changes == null || e.Changes.Any(c => c == null || c.Language == null || c.Title == null))
            return "The subtitle settings are not valid.";
        if (e.Remove.Count == 0 && e.Changes.Count == 0 && e.Add == null) return "Nothing has changed.";
        var touched = e.Remove.Concat(e.Changes.Select(c => c.Index)).ToList();
        if (touched.Any(i => i < 0) || touched.Distinct().Count() != touched.Count) return "The subtitle selection is not valid.";
        if (e.Add is { } add)
        {
            if (add.Path == null || add.Sha256 == null || add.Codec == null || add.Language == null || add.Title == null || !Path.IsPathFullyQualified(add.Path))
                return "The external subtitle settings are not valid.";
            if (!FileExtensions.Contains(Path.GetExtension(add.Path).ToLowerInvariant())) return "Choose an .srt, .ass, .ssa or .vtt file.";
            if ((CheckLanguage(add.Language) ?? CheckTitle(add.Title)) is { } bad) return "New track: " + bad;
        }
        return null;
    }

    public static (RemuxPlan? Plan, string? Error) Plan(ConversionPreset p, RemuxSettings s, SourceProbe source)
    {
        if (s.Subtitles is not { } edit) return (null, "There are no subtitle changes.");
        if (Validate(edit, p) is { } invalid) return (null, invalid);
        if (MetadataRules.WhyNot(p, source) is { } why) return (null, why);
        var all = MetadataRules.Streams(p, source);
        if (!s.Streams.SequenceEqual(all.Select(RemuxStreamPick.From))) return (null, "The file changed since it was opened. Load it again.");
        var subtitles = all.Where(x => x.Type == MediaStreamType.Subtitle).Select(x => x.Index).ToHashSet();
        if (edit.Remove.Concat(edit.Changes.Select(c => c.Index)).Any(i => !subtitles.Contains(i)))
            return (null, "Only existing subtitle tracks can be removed or edited.");

        var streams = new List<MediaStreamInfo>();
        bool madeDefault = false;
        foreach (var x in all.Where(x => !edit.Remove.Contains(x.Index)))
        {
            var now = x;
            if (edit.Changes.FirstOrDefault(c => c.Index == x.Index) is { } c)
            {
                // Values that were already in the file pass as they are; only new ones are validated.
                if (c.Language != (x.Language ?? "") && CheckLanguage(c.Language) is { } l) return (null, $"Stream {x.Index}: {l}");
                if (c.Title != (x.Title ?? ""))
                {
                    if (!CanStoreTitle(p)) return (null, $"{p.Extension[1..].ToUpperInvariant()} files cannot store subtitle track titles.");
                    if (CheckTitle(c.Title) is { } t) return (null, $"Stream {x.Index}: {t}");
                }
                if (c.Forced && !x.IsForced && !CanStoreForced(p)) return (null, "MOV files cannot store the forced flag.");
                madeDefault |= c.Default && !x.IsDefault;
                now = With(x, c.Language, c.Title, c.Default, c.Forced);
            }
            if (now.Type == MediaStreamType.Subtitle && WhyNot(p, now.Codec, now.Index) is { } no) return (null, no + " Remove this track to save.");
            streams.Add(now);
        }
        if (edit.Add is { } add)
        {
            if (WhyNot(p, add.Codec) is { } no) return (null, no);
            if (add.Title.Length > 0 && !CanStoreTitle(p)) return (null, $"{p.Extension[1..].ToUpperInvariant()} files cannot store subtitle track titles.");
            if (add.Forced && !CanStoreForced(p)) return (null, "MOV files cannot store the forced flag.");
            madeDefault |= add.Default;
            streams.Add(With(new MediaStreamInfo(NewIndex, MediaStreamType.Subtitle, add.Codec), add.Language, add.Title, add.Default, add.Forced));
        }
        if (!streams.Any(x => x.Type is MediaStreamType.Video or MediaStreamType.Audio))
            return (null, "The output needs a video or audio stream.");
        var result = streams.Where(x => x.Type == MediaStreamType.Subtitle).ToList();
        int defaults = result.Count(x => x.IsDefault);
        if (madeDefault && defaults > 1) return (null, "Only one subtitle track can be the default.");
        if (Mp4Family(p) && result.Count > 0 && defaults == 0)
            return (null, $"{p.Extension[1..].ToUpperInvariant()} always marks one subtitle track as default. Tick Default on one track.");
        return (new RemuxPlan(streams, true, true) { Subtitles = new(p.Extension, edit) }, null);
    }

    private static MediaStreamInfo With(MediaStreamInfo s, string language, string title, bool isDefault, bool forced)
    {
        var flags = s.Dispositions.Where(d => d is not ("default" or "forced")).ToList();
        if (forced) flags.Insert(0, "forced");
        if (isDefault) flags.Insert(0, "default");
        return s with
        {
            Language = language.Length == 0 ? null : language, Title = title.Length == 0 ? null : title,
            IsDefault = isDefault, IsForced = forced, Dispositions = flags,
        };
    }

    /// <summary>Plain sentences saying what saving will do.</summary>
    public static IReadOnlyList<string> Summary(SourceProbe source, SubtitleEdit e)
    {
        string Name(int i) => source.Streams.FirstOrDefault(s => s.Index == i) is { } s
            ? $"stream {i} ({s.Codec}{(s.Language == null ? "" : ", " + s.Language)}{(s.Title == null ? "" : ", " + s.Title)})" : $"stream {i}";
        var lines = new List<string>();
        lines.AddRange(e.Remove.Select(i => "REMOVE " + Name(i)));
        lines.AddRange(e.Changes.Select(c => "EDIT " + Name(c.Index)));
        if (e.Add is { } a) lines.Add("ADD " + Path.GetFileName(a.Path));
        return lines;
    }

    // ---- verification ----

    private static bool Ignored(string tag) => tag.ToLowerInvariant() is "language" or "title" or "handler_name" or "vendor_id" or "encoder"
        || tag.StartsWith("DURATION", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("BPS", StringComparison.OrdinalIgnoreCase)
        || tag.StartsWith("NUMBER_OF_", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("_STATISTICS", StringComparison.OrdinalIgnoreCase);

    /// <summary>Strict: anything lost or different fails the job. Cue counts and pictures are compared by the service.</summary>
    public static (string? Error, IReadOnlyList<string> Notes) Verify(ConversionPreset p, RemuxPlan plan, SourceProbe source, SourceProbe output)
    {
        var none = Array.Empty<string>();
        (string?, IReadOnlyList<string>) Fail(string why) => (why, none);
        var got = MetadataRules.Streams(p, output);
        if (got.Count != plan.Streams.Count) return Fail($"The output has {got.Count} streams instead of {plan.Streams.Count}.");
        foreach (var type in Enum.GetValues<MediaStreamType>())
        {
            var want = plan.Streams.Where(s => s.Type == type).ToList();
            var have = got.Where(s => s.Type == type).ToList();
            if (want.Count != have.Count) return Fail($"The output has {have.Count} {type} streams instead of {want.Count}.");
            for (int i = 0; i < want.Count; i++)
            {
                var (w, h) = (want[i], have[i]);
                var name = w.Index == NewIndex ? "The new subtitle" : $"Stream {w.Index}";
                if (w.Codec != h.Codec) return Fail($"{name} should be {w.Codec} but is {h.Codec}.");
                if (w.Language != h.Language) return Fail($"{name}: the language was not kept or written.");
                if (w.Title != h.Title) return Fail($"{name}: the title was not kept or written.");
                if (!w.Dispositions.Order().SequenceEqual(h.Dispositions.Order()))
                    return Fail($"{name}: flags differ (expected {Flags(w)}, got {Flags(h)}).");
                var lost = w.Tags.Where(t => !Ignored(t.Key) && !(h.Tags.TryGetValue(t.Key, out var v) && v == t.Value)).Select(t => t.Key).ToList();
                if (lost.Count > 0) return Fail($"{name}: tags were not kept ({string.Join(", ", lost)}).");
                if (type is MediaStreamType.Video or MediaStreamType.Audio && w.Seconds is { } all
                    && (h.Seconds is not { } length || Math.Abs(length - all) > Math.Max(2, all * 0.02)))
                    return Fail($"{name} is not complete.");
            }
        }
        var skip = new[] { "encoder", "major_brand", "minor_version", "compatible_brands", "DURATION" }.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tags = source.Tags.Where(t => !skip.Contains(t.Key) && !(output.Tags.TryGetValue(t.Key, out var v) && v == t.Value)).Select(t => t.Key).ToList();
        if (tags.Count > 0) return Fail("File metadata was not kept: " + string.Join(", ", tags) + ".");
        if (output.Chapters.Count != source.Chapters.Count) return Fail($"The output kept {output.Chapters.Count} of {source.Chapters.Count} chapters.");
        for (int i = 0; i < source.Chapters.Count; i++)
        {
            var (w, h) = (source.Chapters[i], output.Chapters[i]);
            if (w.Title != h.Title || Math.Abs(w.StartNs - h.StartNs) > ChapterEditRules.EndSlackNs || Math.Abs(w.EndNs - h.EndNs) > ChapterEditRules.EndSlackNs)
                return Fail($"Chapter {i + 1} was not kept.");
        }
        if (source.Seconds is { } total)
        {
            // Removing or adding a subtitle may change where the file ends, but it can never cut picture or sound.
            var timed = source.Streams.Where(s => s.Type is MediaStreamType.Video or MediaStreamType.Audio).ToList();
            double least = timed.All(s => s.Seconds != null) && timed.Count > 0 ? timed.Max(s => s.Seconds!.Value)
                : plan.Subtitles!.Edit.Remove.Count == 0 ? total : 0;
            if (output.Seconds is not { } seconds || seconds < least - Math.Max(2, least * 0.02)) return Fail("The output duration is wrong.");
        }
        return (null, none);
    }

    private static string Flags(MediaStreamInfo s) => s.Dispositions.Count == 0 ? "none" : string.Join('+', s.Dispositions);
}
