using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
namespace Vexora.Core;

public record SubtitleLanguage(string Code, string Name)
{
    public override string ToString() => Name;
}

public static class SubtitleLanguages
{
    public static readonly IReadOnlyList<SubtitleLanguage> All = new SubtitleLanguage[]
    {
        new("en", "English"), new("si", "Sinhala"), new("ta", "Tamil"), new("hi", "Hindi"), new("ar", "Arabic"),
        new("zh", "Chinese"), new("nl", "Dutch"), new("fr", "French"), new("de", "German"), new("id", "Indonesian"),
        new("it", "Italian"), new("ja", "Japanese"), new("ko", "Korean"), new("ml", "Malayalam"), new("pt", "Portuguese"),
        new("ru", "Russian"), new("es", "Spanish"), new("te", "Telugu"), new("th", "Thai"), new("tr", "Turkish")
    };

    /// <summary>Turns a provider's code or English name into our two-letter code. Unknown values stay as they are (lower case).</summary>
    public static string Normalize(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        int dash = v.IndexOf('-');
        if (dash > 0) v = v[..dash];
        foreach (var l in All) if (v == l.Code || v == l.Name.ToLowerInvariant()) return l.Code;
        return v;
    }
}

/// <summary>Only what a release name really says. Anything it does not say stays null.</summary>
public sealed record ReleaseInfo(string Normalized, string Title, int? Year, int? Season, int? Episode, int? LastEpisode,
    string? Resolution, string? Source, string? Codec, string? Edition, string? Group)
{
    private static readonly Regex Episodic = new(@"(?<![a-z0-9])(?:s(\d{1,2})[ ._-]?e(\d{1,3})(?:-?e(\d{1,3}))?|(\d{1,2})x(\d{2,3})|season[ ._-]?(\d{1,2})[ ._-]+episode[ ._-]?(\d{1,3}))(?![a-z0-9])", RegexOptions.IgnoreCase);
    private static readonly Regex Ext = new(@"\.(mkv|mp4|avi|mov|wmv|m4v|ts|m2ts|webm|flv|mpg|mpeg|srt|ass|ssa|vtt|zip)$", RegexOptions.IgnoreCase);

    public static ReleaseInfo Parse(string? name)
    {
        var stem = Ext.Replace((name ?? "").Trim(), "");
        var norm = string.Join('.', Regex.Split(stem.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0));
        string? Find(params (string Pattern, string Value)[] map)
        {
            foreach (var (p, v) in map) if (Regex.IsMatch(norm, $@"(?<![a-z0-9])(?:{p})(?![a-z0-9])")) return v;
            return null;
        }
        var res = Find(("2160p|4k|uhd", "2160p"), ("1080[pi]", "1080p"), ("720p", "720p"), ("576p", "576p"), ("480p", "480p"));
        var source = Find(("remux", "remux"), (@"blu\.?ray|bdrip|brrip", "bluray"), (@"web\.?rip", "webrip"),
            (@"web\.?dl|web", "webdl"), ("hdtv", "hdtv"), (@"dvd\.?rip|dvd", "dvd"), ("hdrip", "hdrip"), (@"hdcam|camrip|telesync", "cam"));
        var codec = Find((@"x265|h\.?265|hevc", "h265"), (@"x264|h\.?264|avc", "h264"), ("av1", "av1"), ("xvid|divx", "xvid"));
        var edition = Find(("extended", "extended"), ("unrated", "unrated"), (@"directors?\.cut", "directors cut"),
            ("remastered", "remastered"), ("imax", "imax"), (@"theatrical", "theatrical"));

        int? season = null, episode = null, last = null;
        var ep = Episodic.Match(stem);
        if (ep.Success)
        {
            int? G(int i) => ep.Groups[i].Success ? int.Parse(ep.Groups[i].Value) : null;
            season = G(1) ?? G(4) ?? G(6); episode = G(2) ?? G(5) ?? G(7); last = G(3);
        }

        // Year: the last 19xx/20xx that is not the very first word ("1917.2019" is a film called 1917).
        var tokens = norm.Split('.');
        int yearAt = -1;
        for (int i = 1; i < tokens.Length; i++) if (Regex.IsMatch(tokens[i], "^(19|20)[0-9]{2}$")) yearAt = i;
        int? year = yearAt > 0 ? int.Parse(tokens[yearAt]) : null;

        int end = 0;
        while (end < tokens.Length && end != yearAt && !Regex.IsMatch(tokens[end], @"^(s\d{1,2}(e\d+)*|\d{1,2}x\d{2,3}|season|2160p|1080[pi]|720p|576p|480p|4k|uhd|bluray|blu|bdrip|brrip|web|webrip|webdl|hdtv|dvdrip|hdrip|remux|extended|unrated|remastered|proper|repack)$")) end++;
        var title = string.Join(' ', tokens.Take(end));

        string? group = null;
        var g = Regex.Match(stem, @"-([A-Za-z0-9]{2,})(?:\s*\[[^\]]*\])?$");
        if (g.Success && (res ?? source ?? codec) != null && !Regex.IsMatch(g.Groups[1].Value, "^(dl|rip|ray|hd|[0-9]+p)$", RegexOptions.IgnoreCase))
            group = g.Groups[1].Value.ToLowerInvariant();
        else if (Regex.Match(stem, @"^\[([^\]]+)\]") is { Success: true } lead) group = lead.Groups[1].Value.ToLowerInvariant();

        return new ReleaseInfo(norm, title, year, season, episode, last, res, source, codec, edition, group);
    }
}

public enum MatchLevel { None, TitleOnly, Possible, Strong, ExactName, Hash }

public sealed record SubtitleSearchRequest(string VideoPath, string FileName, long FileSize, string? MovieHash, string Language)
{
    public ReleaseInfo Release { get; } = ReleaseInfo.Parse(FileName);
}

public sealed record SubtitleSearchResult
{
    public required string Provider { get; init; }
    public required string DownloadKey { get; init; }        // provider file id or download address
    public required string ReleaseName { get; init; }
    public required string Language { get; init; }
    public bool HashMatch { get; init; }                     // only ever set from a provider's own hash indicator
    public double? ProviderScore { get; init; }              // filename score, never proof of a hash match
    public bool? HearingImpaired { get; init; }
    public double? Fps { get; init; }
    public string? Title { get; init; }
    public int? Year { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public long Downloads { get; init; }
    public bool Trusted { get; init; }
    public bool MachineTranslated { get; init; }
    public bool PartialName { get; init; }                   // name put together from show + episode + version: never an "exact" name

    public MatchLevel Level { get; init; }
    public string Reason { get; init; } = "";
    public int Points { get; init; }
    public string AlsoOn { get; init; } = "";

    public string LevelText => Level switch
    {
        MatchLevel.Hash => "Hash match", MatchLevel.ExactName => "Exact release-name match", MatchLevel.Strong => "Strong match",
        MatchLevel.Possible => "Possible match", _ => "Title-only match"
    };
    public string Details => string.Join("  •  ", new[]
    {
        Provider + AlsoOn, SubtitleLanguages.Normalize(Language).ToUpperInvariant(),
        HashMatch ? "video hash matched" : "no hash match",
        Season is { } s && Episode is { } e ? $"S{s:00}E{e:00}" : null,
        ReleaseInfo.Parse(ReleaseName).Resolution, Fps > 0 ? $"{Fps:0.###} fps" : null,
        HearingImpaired == true ? "hearing impaired" : null, MachineTranslated ? "machine/AI translated" : null,
        ProviderScore is { } p ? $"provider filename score {p:P0}" : null
    }.Where(x => x != null));
}

public static class SubtitleMatchEvaluator
{
    private static string Clean(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "");

    /// <summary>Returns the result with its level and reason. <see cref="MatchLevel.None"/> means it is for something else.</summary>
    public static SubtitleSearchResult Evaluate(SubtitleSearchRequest request, SubtitleSearchResult result)
    {
        if (result.HashMatch) return result with { Level = MatchLevel.Hash, Points = 100, Reason = "The provider matched this video's file hash" };

        var want = request.Release; var got = ReleaseInfo.Parse(result.ReleaseName);
        if (!result.PartialName && want.Normalized.Length > 0 && want.Normalized == got.Normalized)
            return result with { Level = MatchLevel.ExactName, Points = 90, Reason = "Release name is identical to your file name (not hash verified)" };

        int? season = result.Season ?? got.Season, episode = result.Episode ?? got.Episode, year = result.Year ?? got.Year;
        if (want.Episode != null)
        {
            if (season != null && season != want.Season) return result with { Level = MatchLevel.None, Reason = "Different season" };
            if (episode != null && episode != want.Episode && !(want.Episode >= got.Episode && want.Episode <= got.LastEpisode))
                return result with { Level = MatchLevel.None, Reason = "Different episode" };
        }
        else if (got.Episode != null) return result with { Level = MatchLevel.None, Reason = "Subtitle is for a TV episode" };

        var title = Clean(want.Title);
        bool titleOk = title.Length > 0 && (Clean(got.Title) == title || Clean(result.Title ?? "") == title);
        if (!titleOk) return result with { Level = MatchLevel.None, Reason = "Different title" };
        if (want.Year != null && year != null && Math.Abs(want.Year.Value - year.Value) > 1) return result with { Level = MatchLevel.None, Reason = "Different year" };

        var same = new List<string>(); var differ = new List<string>(); int points = 0;
        void Compare(string label, string? a, string? b, int weight)
        {
            if (a == null || b == null) return;
            if (a == b) { same.Add($"{label} {b}"); points += weight; } else differ.Add($"{label} {b}");
        }
        // Some sites name only the version ("NTb"), without the usual "-GROUP" ending.
        var gotGroup = got.Group ?? (result.PartialName && want.Group != null && got.Normalized.Split('.').Contains(want.Group) ? want.Group : null);
        Compare("group", want.Group, gotGroup, 8);
        Compare("source", want.Source, got.Source, 6);
        Compare("resolution", want.Resolution, got.Resolution, 3);
        Compare("codec", want.Codec, got.Codec, 1);
        Compare("edition", want.Edition, got.Edition, 4);

        bool sameGroup = want.Group != null && want.Group == gotGroup;
        bool sameSource = want.Source != null && want.Source == got.Source;
        bool sameRes = want.Resolution != null && want.Resolution == got.Resolution;
        bool conflict = (want.Source != null && got.Source != null && !sameSource) || want.Edition != got.Edition;
        bool episodeKnown = want.Episode == null || (season != null && episode != null);

        var level = !episodeKnown ? MatchLevel.TitleOnly
            : !conflict && ((sameGroup && (sameSource || sameRes)) || (sameSource && sameRes)) ? MatchLevel.Strong
            : points > 0 ? MatchLevel.Possible : MatchLevel.TitleOnly;

        var reason = "Title matches" + (want.Episode != null && episodeKnown ? $", S{want.Season:00}E{want.Episode:00} matches" : "")
            + (same.Count > 0 ? "; same " + string.Join(", ", same) : "") + (differ.Count > 0 ? "; differs: " + string.Join(", ", differ) : "")
            + (want.Edition != got.Edition && (want.Edition == null || got.Edition == null) ? "; edition may differ" : "");
        return result with { Level = level, Points = points, Reason = reason };
    }

    /// <summary>Filters by language, evaluates, sorts best first and merges the same release offered by two providers.</summary>
    public static IReadOnlyList<SubtitleSearchResult> Rank(SubtitleSearchRequest request, IEnumerable<SubtitleSearchResult> results)
    {
        var sorted = results.Where(r => SubtitleLanguages.Normalize(r.Language) == request.Language)
            .Select(r => Evaluate(request, r)).Where(r => r.Level != MatchLevel.None)
            .OrderByDescending(r => r.Level).ThenByDescending(r => r.Points).ThenBy(r => r.MachineTranslated)
            .ThenByDescending(r => r.Trusted).ThenByDescending(r => r.ProviderScore ?? 0).ThenByDescending(r => r.Downloads);
        var kept = new List<SubtitleSearchResult>();
        foreach (var r in sorted)
        {
            var key = ReleaseInfo.Parse(r.ReleaseName).Normalized;
            int i = kept.FindIndex(k => (k.Provider == r.Provider && k.DownloadKey == r.DownloadKey)
                || (k.Provider != r.Provider && k.HearingImpaired == r.HearingImpaired && ReleaseInfo.Parse(k.ReleaseName).Normalized == key));
            if (i < 0) kept.Add(r);
            else if (kept[i].Provider != r.Provider && !kept[i].AlsoOn.Contains(r.Provider)) kept[i] = kept[i] with { AlsoOn = kept[i].AlsoOn + " + " + r.Provider };
        }
        return kept;
    }
}

public static class MovieHash
{
    private const int Chunk = 65536;
    /// <summary>OpenSubtitles hash: size plus the 64-bit words of the first and last 64 KiB. Null when the file is under 128 KiB.</summary>
    public static string? Compute(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < Chunk * 2) return null;
        ulong hash = (ulong)stream.Length;
        var buffer = new byte[Chunk];
        foreach (long offset in new[] { 0L, stream.Length - Chunk })
        {
            stream.Position = offset;
            stream.ReadExactly(buffer);
            for (int i = 0; i < Chunk; i += 8) hash = unchecked(hash + System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i)));
        }
        return hash.ToString("x16");
    }
}

public sealed class SubtitleException(string message) : Exception(message);

public sealed record SubtitleFile(byte[] Data, string Extension);

/// <summary>Turns a downloaded blob (plain subtitle or zip) into one checked subtitle. Archive paths are never used for writing.</summary>
public static class SubtitleValidator
{
    public const int MaxDownload = 10 * 1024 * 1024;
    public const int MaxSubtitle = 5 * 1024 * 1024;
    private const int MaxEntries = 300;

    /// <summary>"srt", "vtt", "ass" or "ssa" judged from the content, or null when it is not a subtitle.</summary>
    public static string? Detect(byte[] data)
    {
        if (data.Length == 0 || data.Length > MaxSubtitle) return null;
        string text;
        if (data is [0xFF, 0xFE, ..]) text = Encoding.Unicode.GetString(data, 2, data.Length - 2);
        else if (data is [0xFE, 0xFF, ..]) text = Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        else text = data is [0xEF, 0xBB, 0xBF, ..] ? Encoding.UTF8.GetString(data, 3, data.Length - 3) : Encoding.Latin1.GetString(data);
        if (text.Contains('\0')) return null;
        var head = text.TrimStart();
        if (head.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase) || head.StartsWith('{')) return null;
        const string time = @"\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}\s*-->\s*\d{1,2}:\d{2}:\d{2}[,.]\d{1,3}";
        if (head.StartsWith("WEBVTT", StringComparison.Ordinal)) return head.Contains("-->") ? "vtt" : null;
        if (head.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase))
            return Regex.IsMatch(text, @"^Dialogue:", RegexOptions.Multiline) ? (text.Contains("[V4+ Styles]") ? "ass" : "ssa") : null;
        return Regex.IsMatch(text, time) ? "srt" : null;
    }

    public static SubtitleFile Extract(byte[] data, ReleaseInfo video)
    {
        if (data.Length == 0) throw new SubtitleException("The provider sent an empty file.");
        if (data.Length > MaxDownload) throw new SubtitleException("The download is too large.");
        if (data is not [(byte)'P', (byte)'K', ..])
            return Detect(data) is { } e ? new SubtitleFile(data, e) : throw new SubtitleException("The download is not a valid subtitle file.");
        try
        {
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxEntries) throw new SubtitleException("The archive has too many files.");
            var found = new List<(ReleaseInfo Info, SubtitleFile File)>();
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/');
                if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Contains("..")) throw new SubtitleException("The archive contains an unsafe path.");
                if (!Regex.IsMatch(path, @"\.(srt|ass|ssa|vtt)$", RegexOptions.IgnoreCase)) continue;
                using var s = entry.Open();
                using var copy = new MemoryStream();
                var buffer = new byte[81920]; int n;
                while ((n = s.Read(buffer)) > 0)          // count real bytes: the size in the zip header can lie
                {
                    total += n;
                    if (copy.Length + n > MaxSubtitle || total > MaxSubtitle * 8L) throw new SubtitleException("A file in the archive is too large.");
                    copy.Write(buffer, 0, n);
                }
                var bytes = copy.ToArray();
                if (Detect(bytes) is { } ext) found.Add((ReleaseInfo.Parse(path[(path.LastIndexOf('/') + 1)..]), new SubtitleFile(bytes, ext)));
            }
            if (video.Episode != null && found.Count > 1)
                found = found.Where(f => f.Info.Season == video.Season && f.Info.Episode == video.Episode).ToList();
            if (found.Count > 1 && found.Where(f => f.Info.Normalized == video.Normalized).ToList() is { Count: 1 } exact) found = exact;
            return found.Count switch
            {
                1 => found[0].File,
                0 => throw new SubtitleException("The archive has no usable subtitle for this video."),
                _ => throw new SubtitleException("The archive holds several subtitles and none is clearly yours. Choose another result.")
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        { throw new SubtitleException("The archive is damaged."); }
    }
}

public static class SubtitleInstaller
{
    /// <summary>Writes "Video.en.srt" (then "Video.en.2.srt", ...). Never overwrites anything and leaves no partial file behind.</summary>
    public static string Save(SubtitleFile file, string videoPath, string language, string? folder = null)
    {
        // Checked again here, so nothing but a real subtitle (and never a media extension) can be written.
        if (SubtitleValidator.Detect(file.Data) != file.Extension) throw new SubtitleException("The download is not a valid subtitle file.");
        folder ??= Path.GetDirectoryName(Path.GetFullPath(videoPath))!;
        var lang = Regex.IsMatch(language, "^[a-z]{2,3}$") ? language : "und";
        var stem = Path.GetFileNameWithoutExtension(videoPath);
        var temp = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".vexora-part");
        try
        {
            File.WriteAllBytes(temp, file.Data);
            for (int n = 1; n < 1000; n++)
            {
                var target = Path.Combine(folder, $"{stem}.{lang}{(n == 1 ? "" : "." + n)}.{file.Extension}");
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try { File.Move(temp, target, overwrite: false); return target; }
                catch (IOException) when (File.Exists(target)) { }      // appeared in the meantime: try the next number
            }
            throw new IOException("Too many subtitle files with this name already exist.");
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }             // only our own temporary file
    }
}
