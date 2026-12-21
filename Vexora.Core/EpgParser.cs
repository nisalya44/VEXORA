using System.Globalization;
using System.Xml;
using System.Xml.Linq;
namespace Vexora.Core;

public sealed record EpgLimits(int MaxChannels = 20_000, int MaxProgrammes = 500_000, int MaxTitle = 300, int MaxDescription = 4000,
    long MaxDownloadBytes = 100L << 20, long MaxXmlBytes = 300L << 20);

/// <summary>Streaming XMLTV reader. Never resolves DTDs or external entities.</summary>
public static class EpgParser
{
    private static readonly string[] Formats = { "yyyyMMddHHmmss", "yyyyMMddHHmm" };

    /// <summary>XMLTV time to UTC. No zone means UTC. Named zones other than UTC/GMT/Z are refused, not guessed.</summary>
    public static bool TryParseTime(string? text, out DateTime utc, out string? warning)
    {
        utc = default; warning = null;
        var parts = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 2) return false;
        var stamp = parts[0]; var zone = parts.Length == 2 ? parts[1] : "";
        int sign = stamp.IndexOfAny(new[] { '+', '-' });
        if (sign > 0 && zone == "") { zone = stamp[sign..]; stamp = stamp[..sign]; }
        if (!DateTime.TryParseExact(stamp, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return false;
        var offset = TimeSpan.Zero;
        if (zone.Length == 5 && zone[0] is '+' or '-' && zone.Skip(1).All(char.IsAsciiDigit))
        {
            int h = int.Parse(zone.AsSpan(1, 2)), m = int.Parse(zone.AsSpan(3, 2));
            if (h > 14 || m > 59) return false;
            offset = new TimeSpan(h, m, 0) * (zone[0] == '-' ? -1 : 1);
        }
        else if (zone != "" && zone.ToUpperInvariant() is not ("UTC" or "GMT" or "Z"))
        {
            warning = "Unsupported timezone in the guide: " + new string(zone.Where(char.IsLetterOrDigit).Take(8).ToArray());
            return false;
        }
        if (t.Year < 1971 || t.Year > 9000) return false;
        utc = DateTime.SpecifyKind(t - offset, DateTimeKind.Utc);
        return true;
    }

    public static EpgData Parse(Stream xml, EpgLimits? limits = null, DateTime? keepFrom = null, DateTime? keepTo = null, CancellationToken cancel = default)
    {
        var max = limits ?? new EpgLimits();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = max.MaxXmlBytes, CloseInput = false,
        };
        var channels = new Dictionary<string, EpgChannel>(StringComparer.OrdinalIgnoreCase);
        var programmes = new List<EpgProgramme>();
        var warnings = new HashSet<string>();
        int skipped = 0;
        try
        {
            using var r = XmlReader.Create(xml, settings);
            if (r.MoveToContent() != XmlNodeType.Element || r.Name != "tv") throw new InvalidOperationException("This is not an XMLTV file.");
            r.Read();
            while (!r.EOF)
            {
                cancel.ThrowIfCancellationRequested();
                if (r.NodeType != XmlNodeType.Element) { r.Read(); continue; }
                if (r.Name == "channel")
                {
                    var e = (XElement)XNode.ReadFrom(r);
                    var id = Clean((string?)e.Attribute("id"), 200);
                    if (id == null) { skipped++; continue; }
                    if (channels.Count >= max.MaxChannels) { warnings.Add("Channel limit reached; the rest were ignored."); continue; }
                    channels.TryAdd(id, new EpgChannel(id, Texts(e, "display-name", max.MaxTitle),
                        Clean((string?)e.Element("icon")?.Attribute("src"), 1000), Clean((string?)e.Element("url"), 1000)));
                }
                else if (r.Name == "programme")
                {
                    var e = (XElement)XNode.ReadFrom(r);
                    if (programmes.Count >= max.MaxProgrammes) { warnings.Add("Programme limit reached; the rest were ignored."); continue; }
                    var id = Clean((string?)e.Attribute("channel"), 200);
                    var titles = Texts(e, "title", max.MaxTitle);
                    if (!TryParseTime((string?)e.Attribute("start"), out var start, out var w) || id == null || titles.Count == 0)
                    { if (w != null) warnings.Add(w); skipped++; continue; }
                    DateTime? stop = null;
                    if (e.Attribute("stop") is { } s)
                    {
                        if (!TryParseTime(s.Value, out var end, out w) || end <= start) { if (w != null) warnings.Add(w); skipped++; continue; }
                        stop = end;
                    }
                    if ((keepFrom != null && (stop ?? start) < keepFrom) || (keepTo != null && start > keepTo)) continue;
                    var credits = e.Element("credits");
                    List<string> People(string name) => credits?.Elements(name).Select(x => Clean(x.Value, 100)).OfType<string>().Take(30).ToList() ?? new();
                    string? One(string name) => Clean((string?)e.Element(name), 100);
                    programmes.Add(new EpgProgramme
                    {
                        ChannelId = id, StartUtc = start, StopUtc = stop, Titles = titles,
                        SubTitles = Texts(e, "sub-title", max.MaxTitle), Descriptions = Texts(e, "desc", max.MaxDescription),
                        Categories = Texts(e, "category", 100), Date = One("date"), Language = One("language"), OriginalLanguage = One("orig-language"),
                        Country = One("country"), Episode = One("episode-num"), Rating = Clean((string?)e.Element("rating")?.Element("value"), 40),
                        PreviouslyShown = e.Element("previously-shown") != null, Premiere = e.Element("premiere") != null, New = e.Element("new") != null,
                        Directors = People("director"), Actors = People("actor"),
                    });
                }
                else r.Skip();
            }
        }
        catch (XmlException ex) { throw new InvalidOperationException($"The guide XML is damaged or unsafe (line {ex.LineNumber})."); }
        int unknown = programmes.RemoveAll(p => !channels.ContainsKey(p.ChannelId));
        if (unknown > 0) warnings.Add($"{unknown} programme(s) refer to unknown channels.");
        return new EpgData(channels.Values.ToList(), programmes, warnings.Take(10).ToList(), skipped + unknown);
    }

    private static List<EpgText> Texts(XElement e, string name, int max) => e.Elements(name)
        .Select(x => (Lang: Clean((string?)x.Attribute("lang"), 20), Value: Clean(x.Value, max)))
        .Where(x => x.Value != null).Take(8).Select(x => new EpgText(x.Lang, x.Value!)).ToList();

    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Trim().Take(max).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return t.Length == 0 ? null : t;
    }
}
