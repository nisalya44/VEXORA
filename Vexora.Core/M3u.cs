using System.Text;
namespace Vexora.Core;

public class PlaylistData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New playlist";
    public List<string> Paths { get; set; } = new();
    /// <summary>Optional titles of network entries, keyed by URL. Absent in older playlists.json files.</summary>
    public Dictionary<string, string>? Titles { get; set; }
}

public class PlaylistState
{
    public string? SelectedId { get; set; }
    public bool Shuffle { get; set; }
    public int Repeat { get; set; }   // 0 off, 1 all, 2 one
    public List<PlaylistData> Playlists { get; set; } = new();
}

/// <summary>One playlist file entry: a full local path or a network URL, with the #EXTINF title and IPTV attributes when there were any.</summary>
public sealed record M3uEntry(string Source, string? Title, IptvMeta? Meta = null);

/// <summary>The IPTV attributes of an entry. Every field is optional.</summary>
public sealed record IptvMeta(string? TvgId = null, string? TvgName = null, string? TvgLogo = null, string? Group = null,
    string? ChannelNumber = null, string? Language = null, string? Country = null);

/// <summary>Parsed entries, how many source lines were skipped, and whether a size limit cut the list short.</summary>
public sealed record M3uParseResult(List<M3uEntry> Entries, int Skipped, bool Truncated);

public static class M3u
{
    public const int MaxEntries = 50_000, MaxLineLength = 16_384, MaxValueLength = 500, MaxLogoLength = 2048;
    public const long MaxFileBytes = 20 * 1024 * 1024;

    public static string Write(IEnumerable<string> paths) => Write(paths.Select(p => new M3uEntry(p, null)));

    public static string Write(IEnumerable<M3uEntry> entries)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var e in entries)
        {
            if (e.Source.Any(c => c is '\r' or '\n')) continue;          // would inject extra lines
            if (ProtectedUrl.IsLocked(e.Source)) continue;              // not usable outside VEXORA
            bool net = MediaSource.IsNetwork(e.Source);
            if (!net && e.Source.Contains("://")) continue;             // unsupported scheme
            var name = net ? MediaSource.CleanTitle(e.Title) ?? MediaSource.DisplayName(e.Source)
                : (e.Meta != null ? MediaSource.CleanTitle(e.Title) : null) ?? Path.GetFileNameWithoutExtension(e.Source);
            sb.Append("#EXTINF:-1");
            if (e.Meta is { } m)
            {
                Attr(sb, "tvg-id", m.TvgId); Attr(sb, "tvg-name", m.TvgName); Attr(sb, "tvg-logo", m.TvgLogo);
                Attr(sb, "tvg-chno", m.ChannelNumber); Attr(sb, "tvg-language", m.Language); Attr(sb, "tvg-country", m.Country);
                Attr(sb, "group-title", m.Group);
            }
            sb.Append(',').Append(name).Append('\n').Append(e.Source).Append('\n');
        }
        return sb.ToString();
    }

    // M3U has no escape syntax, so a double quote inside a value becomes a single quote and line breaks become spaces.
    private static void Attr(StringBuilder sb, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var v = new string(value.Select(c => char.IsControl(c) ? ' ' : c == '"' ? '\'' : c).ToArray());
        sb.Append(' ').Append(key).Append("=\"").Append(v).Append('"');
    }

    public static List<string> Parse(string text, string baseDir) => ParseEntries(text, baseDir).Select(e => e.Source).ToList();

    public static List<M3uEntry> ParseEntries(string text, string baseDir) => ParsePlaylist(text, baseDir).Entries;

    public static M3uParseResult ParsePlaylist(string text, string baseDir)
    {
        var result = new List<M3uEntry>();
        string? title = null, extGroup = null;
        IptvMeta? meta = null;
        int skipped = 0;
        bool truncated = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Trim('\uFEFF');
            if (line.Length == 0) continue;
            if (line.Length > MaxLineLength) { if (line[0] != '#') { skipped++; title = null; meta = null; extGroup = null; } continue; }
            if (line[0] == '#')
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) (title, meta) = ReadExtInf(line);
                else if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase)) extGroup = Limit(line[8..], MaxValueLength);
                continue;                                              // #EXTVLCOPT and other directives are never applied
            }
            var t = title; var m = meta; var g = extGroup; title = null; meta = null; extGroup = null;   // belongs to this entry only
            if (g != null && m?.Group == null) m = (m ?? new IptvMeta()) with { Group = g };
            if (result.Count >= MaxEntries) { truncated = true; skipped++; continue; }
            try
            {
                if (MediaSource.TryParse(line, out var url, out _)) { result.Add(new M3uEntry(url, t, m)); continue; }
                if (line.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) line = new Uri(line).LocalPath;
                else if (HasScheme(line)) { skipped++; continue; }      // unsupported or malformed URL: never a file path
                result.Add(new M3uEntry(Path.GetFullPath(Path.IsPathRooted(line) ? line : Path.Combine(baseDir, line)), t, m));
            }
            catch { skipped++; }
        }
        return new M3uParseResult(result, skipped, truncated);
    }

    private static string? Limit(string? s, int max)
    {
        var t = new string((s ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (t.Length > max) t = t[..max];
        return t.Length == 0 ? null : t;
    }

    /// <summary>Reads "#EXTINF:duration key="value" key=value,Title". Commas inside quotes never separate the title.</summary>
    private static (string?, IptvMeta?) ReadExtInf(string line)
    {
        var a = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 8, n = line.Length;
        string? title = null;
        while (i < n)
        {
            if (line[i] == ',') { title = MediaSource.CleanTitle(line[(i + 1)..]); break; }
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            int k = i;
            while (i < n && !char.IsWhiteSpace(line[i]) && line[i] is not (',' or '=' or '"')) i++;
            var key = line[k..i];
            if (i < n && line[i] == '"')                               // stray quoted text: step over it
            {
                int close = line.IndexOf('"', i + 1);
                i = close < 0 ? i + 1 : close + 1;
                continue;
            }
            if (i >= n || line[i] != '=') continue;
            i++;
            string value;
            if (i < n && line[i] == '"')
            {
                int close = line.IndexOf('"', i + 1);
                if (close < 0)                                         // unterminated quote: keep the title, drop the value
                {
                    int comma = line.LastIndexOf(',');
                    if (comma > i) title = MediaSource.CleanTitle(line[(comma + 1)..]);
                    break;
                }
                value = line[(i + 1)..close]; i = close + 1;
            }
            else
            {
                int v = i;
                while (i < n && !char.IsWhiteSpace(line[i]) && line[i] != ',') i++;
                value = line[v..i];
            }
            if (key.Length is > 0 and <= 40 && a.Count < 30) a[key] = value;
        }
        string? Get(string key, int max = MaxValueLength) => a.TryGetValue(key, out var v) ? Limit(v, max) : null;
        // A cut-off logo address would be wrong, so an oversized one is dropped instead.
        var logo = Get("tvg-logo", int.MaxValue);
        var m = new IptvMeta(Get("tvg-id"), Get("tvg-name"), logo?.Length > MaxLogoLength ? null : logo, Get("group-title"),
            Get("tvg-chno", 20), Get("tvg-language"), Get("tvg-country"));
        return (title, m == new IptvMeta() ? null : m);
    }

    /// <summary>"xx:..." with a scheme of two or more characters. A drive letter is one character, and Windows file names cannot contain ':'.</summary>
    private static bool HasScheme(string line)
    {
        if (line.Contains("://")) return true;
        int colon = line.IndexOf(':');
        return colon > 1 && char.IsAsciiLetter(line[0]) && line[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');
    }
}
