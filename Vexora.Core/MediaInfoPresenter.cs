using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Vexora.Core;

/// <summary>One label / value line in the Media Information window.</summary>
/// <param name="Muted">True for "Not reported" style values: shown dimmed and not offered for copying.</param>
public sealed record InfoRow(string Label, string Value, string? Note = null, string? CopyValue = null, bool Muted = false)
{
    /// <summary>What the copy button puts on the clipboard (the full text, even when the display was shortened).</summary>
    public string TextToCopy => CopyValue ?? Value;
    public bool CanCopy => !Muted && TextToCopy.Length > 0;
    public bool HasNote => !string.IsNullOrEmpty(Note);
}

/// <summary>A titled card of rows. <see cref="Badge"/> and <see cref="Footnote"/> are null when there is nothing to show.</summary>
public sealed record InfoSection(string Title, IReadOnlyList<InfoRow> Rows, string? Badge = null, string? Footnote = null)
{
    public bool HasBadge => !string.IsNullOrEmpty(Badge);
    public bool HasFootnote => !string.IsNullOrEmpty(Footnote);
}

public enum BannerKind { None, Info, Warning, Error }

/// <summary>The one-line explanation shown above the tabs when something needs saying (parse failed, file missing, ...).</summary>
public sealed record StatusBanner(BannerKind Kind, string Text)
{
    public static readonly StatusBanner None = new(BannerKind.None, "");
}

/// <summary>
/// Turns a <see cref="MediaReport"/> into everything the user can see, copy or export. The window, "Copy Summary", "Copy Full Information"
/// and the TXT / JSON exports all come from here, so they can never disagree with each other. Pure and unit tested.
/// </summary>
public static class MediaInfoPresenter
{
    private const string NotAvailable = MediaInfoFormat.NotAvailable;
    private const string NotReported = MediaInfoFormat.NotReported;
    private const int MaxDisplayChars = 4000;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---------------------------------------------------------------- small helpers
    private static InfoRow Row(string label, string? value, string? note = null)
    {
        bool missing = string.IsNullOrWhiteSpace(value) || value == NotReported || value == NotAvailable;
        return missing ? new InfoRow(label, string.IsNullOrWhiteSpace(value) ? NotReported : value!, note, null, true) : new InfoRow(label, value!, note);
    }

    private static InfoRow Muted(string label, string text, string? note = null) => new(label, text, note, null, true);

    private static string? Tag(RawMediaScan scan, string key) => scan.Metadata.FirstOrDefault(m => m.Key == key)?.Value;

    private static string? Clean(string? text) { var t = MediaInfoFormat.CleanText(text, 500, false); return t.Length == 0 ? null : t; }

    private static bool HasScan(MediaReport r) => r.Scan.Outcome == ParseOutcome.Done || r.Scan.HasData;

    private static string Title(MediaReport r, out bool fromTag) => MediaInfoFormat.ResolveTitle(Tag(r.Scan, "Title"), r.Details.FileName, out fromTag);

    public static string OutcomeText(ParseOutcome o) => o switch
    {
        ParseOutcome.Pending => "Reading media information...",
        ParseOutcome.Done => "Done",
        ParseOutcome.Failed => "Failed",
        ParseOutcome.Skipped => "Skipped",
        ParseOutcome.Timeout => "Timed out",
        ParseOutcome.Canceled => "Canceled",
        ParseOutcome.Unavailable => "Engine unavailable",
        _ => "Not read",
    };

    private static string Plural(int n, string one, string many) => n == 1 ? $"{n} {one}" : $"{n} {many}";

    // ---------------------------------------------------------------- the banner
    public static StatusBanner Status(MediaReport r)
    {
        var s = r.Scan;
        switch (s.Outcome)
        {
            case ParseOutcome.Pending:
                return new(BannerKind.Info, "Reading media information...");
            case ParseOutcome.NotAttempted when !r.Details.Exists:
                return new(BannerKind.Error, r.Details.Error ?? "The file could not be found.");
            case ParseOutcome.NotAttempted:
                return new(BannerKind.Info, "The media information was not read.");
            case ParseOutcome.Done when !s.HasData:
                return new(BannerKind.Warning, "LibVLC read this file but reported no tracks, tags or length. That does not mean the file is damaged or unplayable. The file details below come from Windows.");
            case ParseOutcome.Done:
                return StatusBanner.None;
            case ParseOutcome.Failed:
                return new(BannerKind.Warning, "LibVLC could not read the media information of this file. That does not mean it is invalid or unplayable. The file details below come from Windows." + Suffix(s.Message));
            case ParseOutcome.Timeout:
                return new(BannerKind.Warning, (s.Message ?? "Reading took too long and was stopped.") + (s.HasData ? " Showing what was read so far." : " The file details below are still correct.") + " Press Refresh to try again.");
            case ParseOutcome.Skipped:
                return new(BannerKind.Info, "LibVLC skipped reading this media (it only reads local files). The file details below come from Windows.");
            case ParseOutcome.Canceled:
                return new(BannerKind.Info, "Canceled. Press Refresh to read the media information again.");
            default:
                return new(BannerKind.Error, "The media inspection engine is not available." + Suffix(s.Message));
        }
    }

    private static string Suffix(string? message) => string.IsNullOrWhiteSpace(message) ? "" : " (" + message.Trim() + ")";

    // ---------------------------------------------------------------- one-line summaries of the main streams
    public static string VideoSummary(VideoStreamInfo v)
    {
        var parts = new List<string>();
        if (v.Width > 0 && v.Height > 0)
        {
            var cls = MediaInfoFormat.ResolutionClass(v.Width, v.Height);
            parts.Add(MediaInfoFormat.Resolution(v.Width, v.Height) + (cls != null ? $" ({cls})" : ""));
        }
        if (MediaInfoFormat.FrameRateValue(v.FrameRateNum, v.FrameRateDen) != null) parts.Add(MediaInfoFormat.FrameRate(v.FrameRateNum, v.FrameRateDen));
        var codec = Clean(v.CodecName) ?? v.CodecFourcc;
        if (codec != null) parts.Add(codec);
        return parts.Count > 0 ? string.Join(" \u00B7 ", parts) : NotReported;
    }

    public static string AudioSummary(AudioStreamInfo a)
    {
        var parts = new List<string>();
        var codec = Clean(a.CodecName) ?? a.CodecFourcc;
        if (codec != null) parts.Add(codec);
        if (a.Channels > 0) parts.Add(MediaInfoFormat.Channels(a.Channels));
        if (a.SampleRate > 0) parts.Add(MediaInfoFormat.SampleRate(a.SampleRate));
        if (a.Bitrate > 0) parts.Add(MediaInfoFormat.Bitrate(a.Bitrate));
        return parts.Count > 0 ? string.Join(" \u00B7 ", parts) : NotReported;
    }

    private static string More(int count, string noun) => count > 1 ? $"  (+{count - 1} more {noun})" : "";

    // ---------------------------------------------------------------- Overview tab
    public static IReadOnlyList<InfoSection> Overview(MediaReport r)
    {
        var s = r.Scan; var d = r.Details;
        bool pending = r.IsPending;
        var sections = new List<InfoSection>();

        string title = Title(r, out bool fromTag);
        string kind = s.Video.Count > 0 ? "Video" : s.Audio.Count > 0 ? "Audio only" : s.Subtitles.Count > 0 ? "Subtitles only" : "";
        var media = new List<InfoRow>
        {
            string.IsNullOrEmpty(title) ? Muted("Title", NotAvailable) : new InfoRow("Title", title, fromTag ? null : "No title tag in the file, so the file name is shown."),
            Row("File name", d.FileName, null),
            Row("Location", d.FullPath, null),
            Row("Extension", d.Extension, null),
            kind.Length > 0 ? new InfoRow("Media type", kind) : Muted("Media type", pending ? "Reading..." : HasScan(r) ? NotReported : NotAvailable),
            s.DurationMs > 0 ? new InfoRow("Duration", MediaInfoFormat.Duration(s.DurationMs)) : Muted("Duration", pending ? "Reading..." : NotAvailable),
            d.SizeBytes is { } size ? new InfoRow("File size", MediaInfoFormat.FileSize(size)) : Muted("File size", NotAvailable),
            new InfoRow("Parsing status", OutcomeText(s.Outcome), s.Outcome is ParseOutcome.Done or ParseOutcome.Pending ? null : Clean(s.Message)),
        };
        sections.Add(new InfoSection("Media", media));

        InfoRow Count(string label, int n) => pending ? Muted(label, "Reading...") : HasScan(r) ? new InfoRow(label, n.ToString(Inv)) : Muted(label, NotAvailable);
        var streams = new List<InfoRow>
        {
            Count("Video tracks", s.Video.Count),
            Count("Audio tracks", s.Audio.Count),
            Count("Subtitle tracks (embedded)", s.Subtitles.Count),
        };
        if (r.Live?.Chapters is { } chapters)
            streams.Add(chapters.Count > 0 ? new InfoRow("Embedded chapters", chapters.Count.ToString(Inv)) : new InfoRow("Embedded chapters", "None reported"));
        else
            streams.Add(Muted("Embedded chapters", NotAvailable, "Chapters can only be read for the media that is loaded in VEXORA's player."));
        if (s.Video.Count > 0) streams.Add(new InfoRow("Main video", VideoSummary(s.Video[0]) + More(s.Video.Count, "video tracks")));
        if (s.Audio.Count > 0) streams.Add(new InfoRow("Main audio", AudioSummary(s.Audio[0]) + More(s.Audio.Count, "audio tracks")));
        string? foot = s.OtherTrackCount > 0 ? Plural(s.OtherTrackCount, "other stream (for example a data stream) is", "other streams (for example data streams) are") + " not shown." : null;
        sections.Add(new InfoSection("Streams", streams, null, foot));

        if (r.Live?.Diagnostics is { } p) sections.Add(PlaybackSection(p));
        return sections;
    }

    private static InfoSection PlaybackSection(PlaybackDiagnostics p)
    {
        var rows = new List<InfoRow>
        {
            new("State", p.State),
            new("Position", TimeFormat.Format(p.PositionMs) + (p.DurationMs > 0 ? " of " + TimeFormat.Format(p.DurationMs) : "")),
            p.Seekable is { } sk ? new InfoRow("Seekable", sk ? "Yes" : "No") : Muted("Seekable", NotReported),
            Row("Active audio track", p.ActiveAudio, null),
            Row("Active subtitle track", p.ActiveSubtitle, null),
            p.Speed is { } sp ? new InfoRow("Playback speed", sp.ToString("0.##", Inv) + "\u00D7") : Muted("Playback speed", NotReported),
            Row("Audio output device", p.AudioDevice, null),
            Row("Engine", p.EngineVersion, null),
        };
        return new InfoSection("Playback (live snapshot)", rows, null,
            $"Taken at {p.CapturedAt.ToString("HH:mm:ss", Inv)}. These values do not update by themselves; press Refresh to read them again. Decoder details are not reported by LibVLC, so none are shown.");
    }

    // ---------------------------------------------------------------- Video tab
    public static IReadOnlyList<InfoSection> Video(MediaReport r)
    {
        var list = new List<InfoSection>();
        var tracks = r.Scan.Video;
        for (int i = 0; i < tracks.Count; i++)
        {
            var v = tracks[i];
            var rows = new List<InfoRow>
            {
                new("Track ID", v.Id.ToString(Inv)),
                Row("Description", Clean(v.Description)),
                Row("Language", MediaInfoFormat.Language(v.Language)),
                Row("Codec", Clean(v.CodecName) ?? v.CodecFourcc),
                Row("Codec ID (FourCC)", v.CodecFourcc),
                Row("Original FourCC", v.OriginalFourcc),
                Row("Bitrate", MediaInfoFormat.Bitrate(v.Bitrate)),
                Row("Codec profile", MediaInfoFormat.Profile(v.CodecFourcc, v.Profile)),
                Row("Codec level", MediaInfoFormat.Level(v.CodecFourcc, v.Level)),
                Row("Resolution", MediaInfoFormat.Resolution(v.Width, v.Height)),
                Row("Resolution class", MediaInfoFormat.ResolutionClass(v.Width, v.Height)),
                Row("Frame rate", MediaInfoFormat.FrameRate(v.FrameRateNum, v.FrameRateDen)),
                Row("Aspect ratio", MediaInfoFormat.AspectRatio(v.Width, v.Height, v.SarNum, v.SarDen),
                    v.SarNum > 0 && v.SarDen > 0 && v.SarNum != v.SarDen ? "Includes the sample aspect ratio." : null),
                Row("Sample aspect ratio (SAR)", MediaInfoFormat.SampleAspect(v.SarNum, v.SarDen)),
            };
            if (!MediaInfoFormat.IsNormalOrientation(v.Orientation)) rows.Add(new InfoRow("Orientation", MediaInfoFormat.Orientation(v.Orientation)));
            if (!MediaInfoFormat.IsStandardProjection(v.Projection)) rows.Add(new InfoRow("Projection", MediaInfoFormat.Projection(v.Projection)));
            if (v.Viewpoint is { IsDefault: false } vp)
                rows.Add(new InfoRow("Viewpoint", $"Yaw {vp.Yaw.ToString("0.##", Inv)}\u00B0, pitch {vp.Pitch.ToString("0.##", Inv)}\u00B0, roll {vp.Roll.ToString("0.##", Inv)}\u00B0, field of view {vp.Fov.ToString("0.##", Inv)}\u00B0"));
            string head = tracks.Count > 1 ? $"Video track {i + 1} of {tracks.Count}" : "Video track";
            list.Add(new InfoSection(head, rows, MediaInfoFormat.ResolutionClass(v.Width, v.Height)));
        }
        if (list.Count > 0)
            list.Add(new InfoSection("About these values", Array.Empty<InfoRow>(), null,
                "HDR, Dolby Vision, colour depth and chroma subsampling are not reported by the LibVLC parser that VEXORA uses, so they are not shown. Orientation, projection and viewpoint appear only when the file reports a non-default value."));
        return list;
    }

    // ---------------------------------------------------------------- Audio tab
    private static int? ActiveMatch(IReadOnlyList<AudioStreamInfo> tracks, int? activeId)
    {
        if (activeId is not { } id || id < 0) return null;
        return tracks.Count(t => t.Id == id) == 1 ? id : null;      // only claim "playing" when exactly one track matches
    }

    public static IReadOnlyList<InfoSection> Audio(MediaReport r)
    {
        var list = new List<InfoSection>();
        var tracks = r.Scan.Audio;
        int? active = ActiveMatch(tracks, r.Live?.ActiveAudioId);
        for (int i = 0; i < tracks.Count; i++)
        {
            var a = tracks[i];
            var rows = new List<InfoRow>
            {
                new("Track ID", a.Id.ToString(Inv)),
                Row("Description", Clean(a.Description)),
                Row("Language", MediaInfoFormat.Language(a.Language)),
                Row("Codec", Clean(a.CodecName) ?? a.CodecFourcc),
                Row("Codec ID (FourCC)", a.CodecFourcc),
                Row("Original FourCC", a.OriginalFourcc),
                Row("Bitrate", MediaInfoFormat.Bitrate(a.Bitrate)),
                Row("Sample rate", MediaInfoFormat.SampleRate(a.SampleRate)),
                Row("Channels", MediaInfoFormat.Channels(a.Channels)),
                Muted("Channel layout", NotReported, "LibVLC does not report which speaker is which."),
            };
            if (MediaInfoFormat.Profile(a.CodecFourcc, a.Profile) is { } pr) rows.Add(new InfoRow("Codec profile", pr));
            if (MediaInfoFormat.Level(a.CodecFourcc, a.Level) is { } lv) rows.Add(new InfoRow("Codec level", lv));
            string head = tracks.Count > 1 ? $"Audio track {i + 1} of {tracks.Count}" : "Audio track";
            list.Add(new InfoSection(head, rows, active == a.Id ? "Playing now" : null));
        }
        if (list.Count > 0)
        {
            var notes = new List<string>();
            if (tracks.Any(t => t.Channels > 2)) notes.Add("Only the channel count is a fact. Names such as 5.1 are the usual layout for that count, not something the file reported.");
            if (r.Live != null) notes.Add(active != null ? "\"Playing now\" marks the audio track the player has selected." : "The player's selected audio track could not be matched to exactly one of these tracks, so none is marked.");
            if (notes.Count > 0) list.Add(new InfoSection("About these values", Array.Empty<InfoRow>(), null, string.Join(" ", notes)));
        }
        return list;
    }

    // ---------------------------------------------------------------- Subtitles tab
    public static IReadOnlyList<InfoSection> Subtitles(MediaReport r)
    {
        var list = new List<InfoSection>();
        var tracks = r.Scan.Subtitles;
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            var rows = new List<InfoRow>
            {
                new("Track ID", t.Id.ToString(Inv)),
                Row("Description", Clean(t.Description)),
                Row("Language", MediaInfoFormat.Language(t.Language)),
                Row("Codec", Clean(t.CodecName) ?? t.CodecFourcc),
                Row("Codec ID (FourCC)", t.CodecFourcc),
                Row("Original FourCC", t.OriginalFourcc),
                Row("Encoding", Clean(t.Encoding)),
                Row("Bitrate", MediaInfoFormat.Bitrate(t.Bitrate)),
            };
            string head = tracks.Count > 1 ? $"Embedded subtitle track {i + 1} of {tracks.Count}" : "Embedded subtitle track";
            list.Add(new InfoSection(head, rows, "Inside the media file"));
        }
        if (r.Live?.ExternalSubtitles is { Count: > 0 } ext)
        {
            var rows = new List<InfoRow>();
            for (int i = 0; i < ext.Count; i++)
                rows.Add(new InfoRow(ext.Count > 1 ? $"File {i + 1}" : "File", ext[i], null, ext[i]));
            list.Add(new InfoSection("External subtitle files", rows, "Added by you",
                "These are separate files you loaded in VEXORA. They are not tracks inside the media file."));
        }
        return list;
    }

    // ---------------------------------------------------------------- Metadata tab
    public static IReadOnlyList<InfoSection> Metadata(MediaReport r)
    {
        Title(r, out bool titleFromTag);
        var rows = new List<InfoRow>();
        foreach (var m in r.Scan.Metadata)
        {
            if (m.Key == "Title" && !titleFromTag) continue;           // LibVLC answers with the file name when there is no title tag
            var shown = MediaInfoFormat.Truncate(m.Value, MaxDisplayChars, out bool cut);
            rows.Add(new InfoRow(m.Label, shown, cut ? $"Showing the first {MaxDisplayChars:N0} of {m.Value.Length:N0} characters. Copy gives the full text." : null, cut ? m.Value : null));
        }
        if (rows.Count == 0) return Array.Empty<InfoSection>();
        return new[]
        {
            new InfoSection("Embedded tags", rows, null,
                "Read-only. VEXORA never writes tags to your files, never downloads artwork and never contacts an online service. An artwork URL is shown as text only.")
        };
    }

    // ---------------------------------------------------------------- File Details tab
    public static IReadOnlyList<InfoSection> FileDetailsTab(MediaReport r)
    {
        var d = r.Details;
        var rows = new List<InfoRow>
        {
            Row("Full path", d.FullPath, null),
            Row("File name", d.FileName, null),
            Row("Extension", d.Extension, null),
            new InfoRow("Exists", d.Exists ? "Yes" : "No", d.Error),
        };
        if (d.SizeBytes is { } size)
        {
            rows.Add(new InfoRow("Size", MediaInfoFormat.FileSize(size)));
            rows.Add(new InfoRow("Size in bytes", size.ToString("N0", Inv) + " bytes", null, size.ToString(Inv)));
        }
        rows.Add(d.CreatedLocal is { } c ? new InfoRow("Created", Stamp(c)) : Muted("Created", NotAvailable));
        rows.Add(d.ModifiedLocal is { } m ? new InfoRow("Last modified", Stamp(m)) : Muted("Last modified", NotAvailable));
        rows.Add(d.AccessedLocal is { } a ? new InfoRow("Last accessed", Stamp(a), "Windows does not always keep this value up to date.") : Muted("Last accessed", NotAvailable));
        rows.Add(d.Attributes != null ? new InfoRow("Attributes", d.Attributes) : Muted("Attributes", NotAvailable));
        rows.Add(d.Exists ? new InfoRow("Read-only", d.IsReadOnly ? "Yes" : "No") : Muted("Read-only", NotAvailable));

        var format = new List<InfoRow>
        {
            Row("File extension", d.Extension, "The extension is only part of the name. It is not proof of the real container format."),
            Muted("Container format", NotReported, "LibVLC does not report the container through the API VEXORA uses, so none is claimed."),
        };
        if (!string.IsNullOrWhiteSpace(r.Scan.Mrl)) format.Add(new InfoRow("LibVLC location (MRL)", r.Scan.Mrl!));
        format.Add(new InfoRow("Parsing status", OutcomeText(r.Scan.Outcome), r.Scan.Outcome is ParseOutcome.Done or ParseOutcome.Pending ? null : Clean(r.Scan.Message)));
        if (HasScan(r)) format.Add(new InfoRow("LibVLC finished parsing", r.Scan.IsParsed ? "Yes" : "No"));

        return new[] { new InfoSection("File", rows), new InfoSection("Format and parser", format) };
    }

    private static string Stamp(DateTime t) => t.ToString("dd MMM yyyy, HH:mm:ss", Inv);

    // ---------------------------------------------------------------- tabs that exist
    public static bool HasVideoTab(MediaReport r) => r.Scan.Video.Count > 0;
    public static bool HasAudioTab(MediaReport r) => r.Scan.Audio.Count > 0;
    public static bool HasSubtitleTab(MediaReport r) => r.Scan.Subtitles.Count > 0 || r.Live?.ExternalSubtitles is { Count: > 0 };
    public static bool HasMetadataTab(MediaReport r) => Metadata(r).Count > 0;

    // ---------------------------------------------------------------- copy: summary
    public static string Summary(MediaReport r)
    {
        var s = r.Scan; var lines = new List<string>();
        string title = Title(r, out _);
        if (title.Length > 0) lines.Add("Title: " + title);
        if (s.DurationMs > 0) lines.Add("Duration: " + MediaInfoFormat.Duration(s.DurationMs));
        if (r.Details.SizeBytes is { } size) lines.Add("File size: " + MediaInfoFormat.FileSize(size));
        if (s.Video.Count > 0)
        {
            var v = s.Video[0];
            if (v.Width > 0 && v.Height > 0)
            {
                var cls = MediaInfoFormat.ResolutionClass(v.Width, v.Height);
                lines.Add("Video resolution: " + MediaInfoFormat.Resolution(v.Width, v.Height) + (cls != null ? $" ({cls})" : ""));
            }
            if (MediaInfoFormat.FrameRateValue(v.FrameRateNum, v.FrameRateDen) != null) lines.Add("Frame rate: " + MediaInfoFormat.FrameRate(v.FrameRateNum, v.FrameRateDen));
            if ((Clean(v.CodecName) ?? v.CodecFourcc) is { } vc) lines.Add("Video codec: " + vc);
        }
        if (s.Audio.Count > 0 && (Clean(s.Audio[0].CodecName) ?? s.Audio[0].CodecFourcc) is { } ac) lines.Add("Audio codec: " + ac);
        if (HasScan(r)) lines.Add($"Tracks: {s.Video.Count} video, {s.Audio.Count} audio, {s.Subtitles.Count} subtitle");
        return string.Join(Environment.NewLine, lines);
    }

    // ---------------------------------------------------------------- copy / export: full text
    public static string FullText(MediaReport r, string generator)
    {
        var sb = new StringBuilder();
        sb.AppendLine("VEXORA Media Information");
        sb.AppendLine("Generated: " + r.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss", Inv) + "   " + generator);
        var banner = Status(r);
        if (banner.Kind != BannerKind.None) { sb.AppendLine(); sb.AppendLine("Status: " + banner.Text); }
        AppendTab(sb, "OVERVIEW", Overview(r));
        AppendTab(sb, "VIDEO", Video(r));
        AppendTab(sb, "AUDIO", Audio(r));
        AppendTab(sb, "SUBTITLES", Subtitles(r));
        AppendTab(sb, "METADATA", Metadata(r));
        AppendTab(sb, "FILE DETAILS", FileDetailsTab(r));
        if (r.Live?.Chapters is { Count: > 0 } ch)
        {
            sb.AppendLine(); sb.AppendLine("CHAPTERS"); sb.AppendLine("========");
            for (int i = 0; i < ch.Count; i++)
                sb.AppendLine($"  {i + 1,3}. {TimeFormat.Format(ch[i].StartMs)}  {(string.IsNullOrWhiteSpace(ch[i].Name) ? "(no name)" : ch[i].Name)}");
        }
        return sb.ToString();
    }

    private static void AppendTab(StringBuilder sb, string name, IReadOnlyList<InfoSection> sections)
    {
        if (sections.Count == 0) return;
        sb.AppendLine(); sb.AppendLine(name); sb.AppendLine(new string('=', name.Length));
        foreach (var sec in sections)
        {
            sb.AppendLine();
            sb.AppendLine(sec.Badge == null ? sec.Title : $"{sec.Title}  [{sec.Badge}]");
            foreach (var row in sec.Rows)
            {
                var lines = row.TextToCopy.Split('\n');
                sb.Append("  ").Append(row.Label).Append(": ").AppendLine(lines[0]);
                for (int i = 1; i < lines.Length; i++) sb.Append("      ").AppendLine(lines[i]);
                if (!string.IsNullOrEmpty(row.Note)) sb.Append("      (").Append(row.Note).AppendLine(")");
            }
            if (!string.IsNullOrEmpty(sec.Footnote)) sb.Append("  Note: ").AppendLine(sec.Footnote);
        }
    }

    // ---------------------------------------------------------------- export: JSON
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void Put(JsonObject o, string key, JsonNode? value) { if (value != null) o[key] = value; }
    private static void Put(JsonObject o, string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) o[key] = value; }
    private static void Put(JsonObject o, string key, long? value) { if (value is { } v) o[key] = v; }
    private static void Put(JsonObject o, string key, bool? value) { if (value is { } v) o[key] = v; }
    private static void Put(JsonObject o, string key, double? value) { if (value is { } v) o[key] = v; }
    private static string? Iso(DateTime? t) => t?.ToString("yyyy-MM-ddTHH:mm:ss", Inv);

    private static void PutCodec(JsonObject o, string? name, string? fourcc, string? original, uint bitrate, string? description, string? language, int id)
    {
        o["Id"] = id;
        Put(o, "Description", Clean(description));
        Put(o, "Language", Clean(language));
        Put(o, "Codec", Clean(name));
        Put(o, "CodecId", fourcc);
        Put(o, "OriginalFourcc", original);
        if (bitrate > 0) o["BitrateBitsPerSecond"] = (long)bitrate;
    }

    /// <summary>A structured, indented JSON snapshot. Values the engine did not report are left out, never written as 0 or null.</summary>
    public static string Json(MediaReport r, string generator)
    {
        var s = r.Scan; var d = r.Details;
        var root = new JsonObject();

        var rep = new JsonObject();
        Put(rep, "Generator", generator);
        Put(rep, "GeneratedAt", r.GeneratedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", Inv));
        root["Report"] = rep;

        var gen = new JsonObject();
        string title = Title(r, out bool fromTag);
        Put(gen, "Title", title);
        Put(gen, "TitleSource", fromTag ? "tag" : "file name");
        Put(gen, "FileName", d.FileName);
        Put(gen, "MediaKind", s.Video.Count > 0 ? "Video" : s.Audio.Count > 0 ? "Audio only" : null);
        if (s.DurationMs > 0) { gen["DurationMs"] = s.DurationMs; gen["Duration"] = MediaInfoFormat.Duration(s.DurationMs); }
        if (HasScan(r)) { gen["VideoTrackCount"] = s.Video.Count; gen["AudioTrackCount"] = s.Audio.Count; gen["SubtitleTrackCount"] = s.Subtitles.Count; }
        if (r.Live?.Chapters is { Count: > 0 } chs) gen["ChapterCount"] = chs.Count;
        root["General"] = gen;

        var file = new JsonObject();
        Put(file, "FullPath", d.FullPath);
        Put(file, "FileName", d.FileName);
        Put(file, "Extension", d.Extension);
        file["Exists"] = d.Exists;
        Put(file, "SizeBytes", d.SizeBytes);
        if (d.SizeBytes is { } sz) file["Size"] = MediaInfoFormat.FileSize(sz);
        Put(file, "Created", Iso(d.CreatedLocal));
        Put(file, "Modified", Iso(d.ModifiedLocal));
        Put(file, "Accessed", Iso(d.AccessedLocal));
        Put(file, "Attributes", d.Attributes);
        if (d.Exists) file["ReadOnly"] = d.IsReadOnly;
        Put(file, "Problem", d.Error);
        Put(file, "LibVlcMrl", s.Mrl);
        root["File"] = file;

        var visibleMeta = Metadata(r).SelectMany(x => x.Rows).ToList();
        if (visibleMeta.Count > 0)
        {
            var meta = new JsonObject();
            foreach (var m in s.Metadata)
            {
                if (m.Key == "Title" && !fromTag) continue;
                meta[m.Key] = m.Value;
            }
            root["Metadata"] = meta;
        }

        if (s.Video.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var v in s.Video)
            {
                var o = new JsonObject();
                PutCodec(o, v.CodecName, v.CodecFourcc, v.OriginalFourcc, v.Bitrate, v.Description, v.Language, v.Id);
                if (v.Profile >= 0) o["Profile"] = v.Profile;
                if (v.Level >= 0) o["Level"] = v.Level;
                if (v.Width > 0 && v.Height > 0)
                {
                    o["Width"] = (long)v.Width; o["Height"] = (long)v.Height;
                    o["Resolution"] = MediaInfoFormat.Resolution(v.Width, v.Height);
                    Put(o, "ResolutionClass", MediaInfoFormat.ResolutionClass(v.Width, v.Height));
                    Put(o, "AspectRatio", MediaInfoFormat.AspectRatio(v.Width, v.Height, v.SarNum, v.SarDen));
                }
                if (MediaInfoFormat.FrameRateValue(v.FrameRateNum, v.FrameRateDen) is { } fps) { o["FrameRate"] = Math.Round(fps, 3); o["FrameRateText"] = MediaInfoFormat.FrameRate(v.FrameRateNum, v.FrameRateDen); }
                if (v.SarNum > 0 && v.SarDen > 0) o["SampleAspectRatio"] = $"{v.SarNum}:{v.SarDen}";
                if (!MediaInfoFormat.IsNormalOrientation(v.Orientation)) o["Orientation"] = MediaInfoFormat.Orientation(v.Orientation);
                if (!MediaInfoFormat.IsStandardProjection(v.Projection)) o["Projection"] = MediaInfoFormat.Projection(v.Projection);
                if (v.Viewpoint is { IsDefault: false } vp) o["Viewpoint"] = new JsonObject { ["Yaw"] = vp.Yaw, ["Pitch"] = vp.Pitch, ["Roll"] = vp.Roll, ["FieldOfView"] = vp.Fov };
                arr.Add(o);
            }
            root["VideoTracks"] = arr;
        }

        if (s.Audio.Count > 0)
        {
            var arr = new JsonArray();
            int? active = ActiveMatch(s.Audio, r.Live?.ActiveAudioId);
            foreach (var a in s.Audio)
            {
                var o = new JsonObject();
                PutCodec(o, a.CodecName, a.CodecFourcc, a.OriginalFourcc, a.Bitrate, a.Description, a.Language, a.Id);
                if (a.Profile >= 0) o["Profile"] = a.Profile;
                if (a.Level >= 0) o["Level"] = a.Level;
                if (a.SampleRate > 0) { o["SampleRateHz"] = (long)a.SampleRate; o["SampleRate"] = MediaInfoFormat.SampleRate(a.SampleRate); }
                if (a.Channels > 0) { o["Channels"] = (long)a.Channels; o["ChannelDescription"] = MediaInfoFormat.Channels(a.Channels); }
                if (active == a.Id) o["PlayingNow"] = true;
                arr.Add(o);
            }
            root["AudioTracks"] = arr;
        }

        if (s.Subtitles.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var t in s.Subtitles)
            {
                var o = new JsonObject();
                PutCodec(o, t.CodecName, t.CodecFourcc, t.OriginalFourcc, t.Bitrate, t.Description, t.Language, t.Id);
                Put(o, "Encoding", Clean(t.Encoding));
                o["Embedded"] = true;
                arr.Add(o);
            }
            root["SubtitleTracks"] = arr;
        }

        if (r.Live?.ExternalSubtitles is { Count: > 0 } ext)
        {
            var arr = new JsonArray();
            foreach (var f in ext) arr.Add(f);
            root["ExternalSubtitleFiles"] = arr;
        }

        if (r.Live?.Chapters is { Count: > 0 } chapters)
        {
            var arr = new JsonArray();
            for (int i = 0; i < chapters.Count; i++)
            {
                var o = new JsonObject { ["Index"] = i + 1, ["StartMs"] = chapters[i].StartMs, ["Start"] = TimeFormat.Format(chapters[i].StartMs) };
                if (chapters[i].DurationMs > 0) o["DurationMs"] = chapters[i].DurationMs;
                Put(o, "Name", Clean(chapters[i].Name));
                arr.Add(o);
            }
            root["Chapters"] = arr;
        }

        if (r.Live?.Diagnostics is { } p)
        {
            var o = new JsonObject();
            Put(o, "State", p.State);
            o["PositionMs"] = p.PositionMs;
            if (p.DurationMs > 0) o["DurationMs"] = p.DurationMs;
            Put(o, "Seekable", p.Seekable);
            Put(o, "ActiveAudioTrack", p.ActiveAudio);
            Put(o, "ActiveSubtitleTrack", p.ActiveSubtitle);
            Put(o, "PlaybackSpeed", p.Speed);
            Put(o, "AudioOutputDevice", p.AudioDevice);
            Put(o, "Engine", p.EngineVersion);
            o["CapturedAt"] = p.CapturedAt.ToString("yyyy-MM-ddTHH:mm:ss", Inv);
            root["PlaybackSnapshot"] = o;
        }

        var ps = new JsonObject { ["Outcome"] = s.Outcome.ToString(), ["IsParsed"] = s.IsParsed };
        Put(ps, "Message", Clean(s.Message));
        root["ParserStatus"] = ps;

        return root.ToJsonString(JsonOptions);
    }
}
