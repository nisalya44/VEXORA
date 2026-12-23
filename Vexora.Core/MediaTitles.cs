using System.Text.RegularExpressions;

namespace Vexora.Core;

public enum TitleKind { Unmatched, Movie, Episode }

public record ParsedTitle(TitleKind Kind, string Path, string Title = "", int? Year = null,
    int Season = 0, IReadOnlyList<int>? Episodes = null, string EpisodeTitle = "");

/// <summary>Deterministic offline recognition from file and folder names. Never touches the file.</summary>
public static class MediaTitleParser
{
    const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly Regex Sxe = new(@"(?<![\p{L}\d])S(?<s>\d{1,2})[ ._-]?E(?<e>\d{1,3})(?:-?E(?<m>\d{1,3})|-(?<m>\d{1,3})(?!\d))?(?![\p{L}\d])", O);
    static readonly Regex Cross = new(@"(?<![\p{L}\d])(?<s>\d{1,2})x(?<e>\d{2,3})(?![\p{L}\d])", O);
    static readonly Regex YearTag = new(@"(?<![\p{L}\d])[\(\[]?(?<y>(?:19|20)\d\d)[\)\]]?(?![\p{L}\d])", O);
    static readonly Regex Noise = new(@"(?<![\p{L}\d])(480p|720p|1080p|2160p|4k|blu-?ray|brrip|bdrip|web-?dl|webrip|hdtv|dvdrip|x26[45]|h\.?26[45]|hevc|aac|ac3|dts|remux)(?![\p{L}\d])", O);
    static readonly Regex SeasonDir = new(@"^(season[ ._-]*\d{1,2}|specials)$", O);

    public static ParsedTitle Parse(string path)
    {
        var parts = path.Split('/', '\\');
        var file = parts[^1];
        var dot = file.LastIndexOf('.');
        var name = dot > 0 ? file[..dot] : file;

        var m = Sxe.Match(name);
        if (!m.Success) m = Cross.Match(name);
        if (m.Success)
        {
            var series = Clean(name[..m.Index]);
            if (series.Length == 0)
            {
                var i = parts.Length - 2;
                if (i >= 0 && SeasonDir.IsMatch(parts[i])) i--;
                if (i >= 0 && !parts[i].EndsWith(':')) series = Clean(parts[i]);
            }
            if (series.Length == 0) return new(TitleKind.Unmatched, path);
            int first = int.Parse(m.Groups["e"].Value);
            int last = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : first;
            if (last < first || last - first > 9) last = first;
            var rest = name[(m.Index + m.Length)..];
            var noise = Noise.Match(rest);
            if (noise.Success) rest = rest[..noise.Index];
            return new(TitleKind.Episode, path, series, null, int.Parse(m.Groups["s"].Value),
                Enumerable.Range(first, last - first + 1).ToArray(), Clean(rest));
        }

        // Last year wins, so "Blade Runner 2049 (2017)" and "1917 (2019)" keep their titles.
        var year = YearTag.Matches(name).LastOrDefault(y => y.Index > 0);
        if (year is not null && Clean(name[..year.Index]) is { Length: > 0 } title)
            return new(TitleKind.Movie, path, title, int.Parse(year.Groups["y"].Value));
        return new(TitleKind.Unmatched, path, Clean(name));
    }

    static string Clean(string s)
    {
        var noise = Noise.Match(s);
        if (noise.Success) s = s[..noise.Index];
        return Regex.Replace(s.Replace('.', ' ').Replace('_', ' '), @"\s+", " ").Trim(' ', '-', '(', '[');
    }
}
