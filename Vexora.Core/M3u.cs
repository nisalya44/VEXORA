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

/// <summary>One playlist file entry: a full local path or a network URL, with the #EXTINF title when there was one.</summary>
public sealed record M3uEntry(string Source, string? Title);

public static class M3u
{
    public static string Write(IEnumerable<string> paths) => Write(paths.Select(p => new M3uEntry(p, null)));

    public static string Write(IEnumerable<M3uEntry> entries)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var e in entries)
        {
            var name = MediaSource.IsNetwork(e.Source)
                ? MediaSource.CleanTitle(e.Title) ?? MediaSource.DisplayName(e.Source)
                : Path.GetFileNameWithoutExtension(e.Source);
            sb.Append("#EXTINF:-1,").Append(name).Append('\n').Append(e.Source).Append('\n');
        }
        return sb.ToString();
    }

    public static List<string> Parse(string text, string baseDir) => ParseEntries(text, baseDir).Select(e => e.Source).ToList();

    public static List<M3uEntry> ParseEntries(string text, string baseDir)
    {
        var result = new List<M3uEntry>();
        string? title = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Trim('\uFEFF');
            if (line.Length == 0) continue;
            if (line[0] == '#')
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) title = TitleOf(line);
                continue;
            }
            var t = title; title = null;                                   // a title belongs to the next entry only
            try
            {
                if (MediaSource.TryParse(line, out var url, out _)) { result.Add(new M3uEntry(url, t)); continue; }
                if (line.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) line = new Uri(line).LocalPath;
                else if (HasScheme(line)) continue;                        // unsupported or malformed URL: skip, never a file path
                result.Add(new M3uEntry(Path.GetFullPath(Path.IsPathRooted(line) ? line : Path.Combine(baseDir, line)), t));
            }
            catch { /* skip invalid entry */ }
        }
        return result;
    }

    /// <summary>"xx:..." with a scheme of two or more characters. A drive letter is one character, and Windows file names cannot contain ':'.</summary>
    private static bool HasScheme(string line)
    {
        if (line.Contains("://")) return true;
        int colon = line.IndexOf(':');
        return colon > 1 && char.IsAsciiLetter(line[0]) && line[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');
    }

    /// <summary>The text after the first comma that is not inside quotes (IPTV lists put quoted attributes before it).</summary>
    private static string? TitleOf(string extinf)
    {
        bool quoted = false;
        for (int i = 8; i < extinf.Length; i++)
        {
            if (extinf[i] == '"') quoted = !quoted;
            else if (extinf[i] == ',' && !quoted) return MediaSource.CleanTitle(extinf[(i + 1)..]);
        }
        return null;
    }
}
