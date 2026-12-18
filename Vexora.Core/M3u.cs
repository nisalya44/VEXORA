using System.Text;
namespace Vexora.Core;

public class PlaylistData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New playlist";
    public List<string> Paths { get; set; } = new();
}

public class PlaylistState
{
    public string? SelectedId { get; set; }
    public bool Shuffle { get; set; }
    public int Repeat { get; set; }   // 0 off, 1 all, 2 one
    public List<PlaylistData> Playlists { get; set; } = new();
}

public static class M3u
{
    public static string Write(IEnumerable<string> paths)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var p in paths) sb.Append("#EXTINF:-1,").Append(Path.GetFileNameWithoutExtension(p)).Append('\n').Append(p).Append('\n');
        return sb.ToString();
    }

    public static List<string> Parse(string text, string baseDir)
    {
        var result = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Trim('\uFEFF');
            if (line.Length == 0 || line[0] == '#') continue;
            try
            {
                if (line.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) line = new Uri(line).LocalPath;
                if (line.Contains("://")) continue;
                result.Add(Path.GetFullPath(Path.IsPathRooted(line) ? line : Path.Combine(baseDir, line)));
            }
            catch { /* skip invalid entry */ }
        }
        return result;
    }
}
