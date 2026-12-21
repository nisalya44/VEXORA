namespace Vexora.Core;

public enum EpgWhen { Any, Current, Upcoming }

/// <summary>An immutable lookup of programmes by guide channel, sorted by start time.</summary>
public sealed class EpgSchedule
{
    private static readonly TimeSpan OpenEndedLimit = TimeSpan.FromHours(24);
    private readonly Dictionary<EpgKey, EpgProgramme[]> _byChannel = new();

    public EpgSchedule(IEnumerable<(string SourceId, EpgData Data)> sources)
    {
        foreach (var (id, data) in sources)
            foreach (var g in data.Programmes.GroupBy(p => p.ChannelId, StringComparer.OrdinalIgnoreCase))
            {
                var channel = data.Channels.FirstOrDefault(c => string.Equals(c.Id, g.Key, StringComparison.OrdinalIgnoreCase))?.Id ?? g.Key;
                _byChannel[new(id, channel)] = g.OrderBy(p => p.StartUtc).ToArray();
            }
    }

    public EpgProgramme[] For(EpgKey? key) => key is { } k && _byChannel.TryGetValue(k, out var a) ? a : Array.Empty<EpgProgramme>();

    private static int FirstAfter(EpgProgramme[] a, DateTime t)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (a[mid].StartUtc <= t) lo = mid + 1; else hi = mid; }
        return lo;
    }

    /// <summary>The latest-starting programme on air. One with no stop lasts until the next starts (24 h at most).</summary>
    public EpgProgramme? Current(EpgKey? key, DateTime now)
    {
        var a = For(key);
        int next = FirstAfter(a, now);
        for (int i = next - 1; i >= 0 && now - a[i].StartUtc < TimeSpan.FromHours(48); i--)
            if (a[i].StopUtc is { } stop ? now < stop : i == next - 1 && now - a[i].StartUtc < OpenEndedLimit) return a[i];
        return null;
    }

    public EpgProgramme? Next(EpgKey? key, DateTime now) { var a = For(key); int i = FirstAfter(a, now); return i < a.Length ? a[i] : null; }

    public IEnumerable<EpgProgramme> Window(EpgKey? key, DateTime from, DateTime to) =>
        For(key).Where(p => p.StartUtc < to && (p.StopUtc is { } s ? s > from : p.StartUtc >= from));

    public static double? Progress(EpgProgramme p, DateTime now) =>
        p.StopUtc is { } s ? Math.Clamp((now - p.StartUtc).TotalSeconds / (s - p.StartUtc).TotalSeconds * 100, 0, 100) : null;

    public List<(IptvChannel Channel, EpgProgramme Programme)> Search(IEnumerable<(IptvChannel Channel, EpgKey Key)> channels,
        string text, EpgWhen when, DateTime now, int limit = 500, CancellationToken cancel = default)
    {
        var s = text.Trim();
        var hits = new List<(IptvChannel, EpgProgramme)>();
        bool Has(string? v) => v != null && v.Contains(s, StringComparison.CurrentCultureIgnoreCase);
        foreach (var (c, key) in channels)
        {
            cancel.ThrowIfCancellationRequested();
            bool channel = Has(c.DisplayTitle) || Has(key.XmlTvId);
            var current = Current(key, now);
            foreach (var p in For(key))
            {
                if (when == EpgWhen.Current && p != current) continue;
                if (when == EpgWhen.Upcoming && p.StartUtc <= now) continue;
                if (when == EpgWhen.Any && p != current && p.StartUtc <= now) continue;   // finished shows are not listed
                if (channel || p.Titles.Concat(p.SubTitles).Concat(p.Descriptions).Concat(p.Categories).Any(t => Has(t.Value))) hits.Add((c, p));
            }
        }
        return hits.OrderBy(h => h.Item2.StartUtc).Take(limit).ToList();
    }
}
