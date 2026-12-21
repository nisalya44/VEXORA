namespace Vexora.Core;

public enum EpgMatchKind { Manual, TvgId, Name, Ambiguous, None }
public readonly record struct EpgKey(string SourceId, string XmlTvId);
public sealed record EpgMatch(EpgMatchKind Kind, EpgKey? Key);

/// <summary>Matches IPTV channels to guide channels. Never changes the playlist or channel.</summary>
public static class EpgMatcher
{
    public static string Normalize(string? name) => new((name ?? "").Where(c => char.IsLetterOrDigit(c) || c == '+'
        || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark)
        .Select(char.ToLowerInvariant).ToArray());

    /// <param name="sources">Enabled sources in the user's order: for an exact TVG ID the first one wins.</param>
    public static Dictionary<string, EpgMatch> Match(IReadOnlyList<IptvChannel> channels,
        IReadOnlyList<(string SourceId, List<EpgChannel> Channels)> sources, IReadOnlyList<EpgMapping> manual)
    {
        var byId = new Dictionary<string, EpgKey>(StringComparer.OrdinalIgnoreCase);
        var exists = new HashSet<EpgKey>();
        var byName = new Dictionary<string, HashSet<EpgKey>>();
        foreach (var (source, list) in sources)
            foreach (var c in list)
            {
                var key = new EpgKey(source, c.Id);
                exists.Add(key); byId.TryAdd(c.Id, key);
                foreach (var n in c.Names.Select(x => Normalize(x.Value)).Where(x => x.Length >= 3))
                    (byName.TryGetValue(n, out var set) ? set : byName[n] = new()).Add(key);
            }
        var names = channels.Where(c => string.IsNullOrWhiteSpace(c.TvgId)).GroupBy(c => Normalize(c.TvgName ?? c.Title)).ToDictionary(g => g.Key, g => g.Count());
        var pinned = manual.GroupBy(m => m.IptvChannelId).ToDictionary(g => g.Key, g => g.Last());
        var result = new Dictionary<string, EpgMatch>();
        foreach (var c in channels)
        {
            EpgMatch m = new(EpgMatchKind.None, null);
            if (pinned.TryGetValue(c.Id, out var p) && exists.Contains(new(p.SourceId, p.XmlTvId))) m = new(EpgMatchKind.Manual, new EpgKey(p.SourceId, p.XmlTvId));
            else if (pinned.ContainsKey(c.Id)) { }          // the chosen guide is off or gone: do not substitute another
            else if (!string.IsNullOrWhiteSpace(c.TvgId)) { if (byId.TryGetValue(c.TvgId.Trim(), out var k)) m = new(EpgMatchKind.TvgId, k); }
            else
            {
                var n = Normalize(c.TvgName ?? c.Title);
                if (byName.TryGetValue(n, out var set))
                    m = set.Count == 1 && names[n] == 1 ? new(EpgMatchKind.Name, set.First()) : new(EpgMatchKind.Ambiguous, null);
            }
            result[c.Id] = m;
        }
        return result;
    }
}
