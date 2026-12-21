namespace Vexora.Core;

/// <summary>The IPTV catalogue rules: import, refresh, matching and the user's edits. No file or UI access.</summary>
public sealed class IptvCatalog
{
    public const int MaxPlaylists = 100, MaxTotalChannels = 100_000, MaxTags = 20, MaxTagLength = 40;
    public List<IptvPlaylist> Playlists { get; } = new();
    public bool Dirty { get; set; }

    public IEnumerable<IptvChannel> Visible => Playlists.SelectMany(p => p.Channels).Where(c => !c.Hidden);
    public IptvChannel? Find(string id) => Playlists.SelectMany(p => p.Channels).FirstOrDefault(c => c.Id == id);
    public IptvPlaylist? FindByFile(string file) => Playlists.FirstOrDefault(p => string.Equals(p.FilePath, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>Keeps streams and existing local files. Network shares are skipped so a playlist cannot make Windows sign in to a server.</summary>
    public static (List<M3uEntry> Entries, int Skipped, int Duplicates) Prepare(M3uParseResult parsed, Func<string, bool> fileExists)
    {
        var seen = new HashSet<string>(MediaSource.Comparer);
        var list = new List<M3uEntry>();
        int skipped = parsed.Skipped, duplicates = 0;
        foreach (var e in parsed.Entries)
        {
            if (!MediaSource.IsNetwork(e.Source) && (e.Source.StartsWith(@"\\") || e.Source.StartsWith("//") || !fileExists(e.Source))) { skipped++; continue; }
            if (seen.Add(e.Source)) list.Add(e); else duplicates++;
        }
        return (list, skipped, duplicates);
    }

    /// <summary>Imports a file, or refreshes it when the same file was imported before.</summary>
    public IptvImportReport Import(string file, string name, M3uParseResult parsed, Func<string, bool> fileExists, DateTime utcNow)
    {
        var (entries, skipped, duplicates) = Prepare(parsed, fileExists);
        var p = FindByFile(file);
        if (entries.Count == 0) throw new InvalidOperationException("No supported channels were found. The catalogue was not changed.");
        if (p == null && Playlists.Count >= MaxPlaylists) throw new InvalidOperationException("The playlist limit has been reached.");
        int others = Playlists.Where(x => x != p).Sum(x => x.Channels.Count);
        if (others + entries.Count > MaxTotalChannels) throw new InvalidOperationException("The catalogue channel limit would be exceeded.");
        if (p == null)
        {
            p = new IptvPlaylist { Name = MediaSource.CleanTitle(name) ?? "Playlist", FilePath = file, ImportedUtc = utcNow };
            Playlists.Add(p);
        }

        var incoming = entries.Select(e => FromEntry(e, p.Id)).ToList();
        var match = Match(p.Channels, incoming);
        int added = 0, updated = 0, removed = 0;
        var result = new List<IptvChannel>(incoming.Count);
        foreach (var n in incoming)
        {
            if (!match.TryGetValue(n, out var old)) { result.Add(n); added++; continue; }
            bool changed = old.Missing || old.Url != n.Url || old.Title != n.Title || old.TvgId != n.TvgId || old.TvgName != n.TvgName
                || old.TvgLogo != n.TvgLogo || old.ChannelNumber != n.ChannelNumber || old.Group != n.Group || old.Language != n.Language || old.Country != n.Country;
            if (changed) updated++;
            (old.Url, old.Title, old.TvgId, old.TvgName, old.TvgLogo) = (n.Url, n.Title, n.TvgId, n.TvgName, n.TvgLogo);
            (old.ChannelNumber, old.Group, old.Language, old.Country, old.Missing) = (n.ChannelNumber, n.Group, n.Language, n.Country, false);
            result.Add(old);
        }
        var kept = match.Values.ToHashSet();
        foreach (var old in p.Channels.Where(c => !kept.Contains(c)))
        {
            if (!old.Missing) removed++;
            if (old.HasUserData) { old.Missing = true; result.Add(old); }
        }
        p.Channels = result;
        p.LastImportUtc = utcNow;
        Recount(p);
        Dirty = true;
        return new IptvImportReport(p.Id, added, updated, removed, skipped, duplicates, parsed.Truncated);
    }

    private static IptvChannel FromEntry(M3uEntry e, string playlistId)
    {
        var m = e.Meta ?? new IptvMeta();
        var title = e.Title != null && !e.Title.Contains("://") ? e.Title : m.TvgName;
        if (title == null || title.Contains("://"))
            title = MediaSource.IsNetwork(e.Source) ? "Channel (" + new Uri(e.Source).Host + ")" : Path.GetFileNameWithoutExtension(e.Source);
        return new IptvChannel
        {
            PlaylistId = playlistId, Url = e.Source, Title = title, TvgId = m.TvgId, TvgName = m.TvgName, TvgLogo = m.TvgLogo,
            ChannelNumber = m.ChannelNumber, Group = m.Group, Language = m.Language, Country = m.Country,
        };
    }

    /// <summary>Pairs new channels with old ones: unique tvg-id, then stream URL, then a strict fallback for rotated tokens.</summary>
    private static Dictionary<IptvChannel, IptvChannel> Match(List<IptvChannel> old, List<IptvChannel> incoming)
    {
        var map = new Dictionary<IptvChannel, IptvChannel>();
        var used = new HashSet<IptvChannel>();

        void Pass<TKey>(Func<IptvChannel, TKey?> key, IEqualityComparer<TKey> comparer) where TKey : class
        {
            Dictionary<TKey, IptvChannel?> Unique(IEnumerable<IptvChannel> source)
            {
                var d = new Dictionary<TKey, IptvChannel?>(comparer);
                foreach (var c in source) if (key(c) is { } k) d[k] = d.ContainsKey(k) ? null : c;   // ambiguous keys match nothing
                return d;
            }
            var before = Unique(old.Where(c => !used.Contains(c)));
            foreach (var (k, n) in Unique(incoming.Where(c => !map.ContainsKey(c))))
                if (n != null && before.TryGetValue(k, out var o) && o != null) { map[n] = o; used.Add(o); }
        }

        Pass(c => c.TvgId, StringComparer.OrdinalIgnoreCase);
        Pass(c => c.Url, MediaSource.Comparer);
        // same name, group and number or the same address apart from its query: a title alone is never enough
        Pass(c => c.ChannelNumber == null ? null : $"{c.Title}\n{c.Group}\n{c.ChannelNumber}", StringComparer.Ordinal);
        Pass(c => MediaSource.IsNetwork(c.Url) ? $"{c.Title}\n{new Uri(c.Url).GetLeftPart(UriPartial.Path)}" : null, StringComparer.Ordinal);
        return map;
    }

    private static void Recount(IptvPlaylist p) => p.ChannelCount = p.Channels.Count(c => !c.Hidden);

    private void Change(string id, Action<IptvChannel> edit)
    {
        if (Find(id) is not { } c) return;
        edit(c);
        foreach (var p in Playlists.Where(p => p.Id == c.PlaylistId)) Recount(p);
        Dirty = true;
    }

    public void SetFavorite(string id, bool value) => Change(id, c => c.IsFavorite = value);
    public void SetTitle(string id, string? title) => Change(id, c => { var t = MediaSource.CleanTitle(title); c.CustomTitle = t == c.Title ? null : t; });
    public void SetGroup(string id, string? group) => Change(id, c => { var g = MediaSource.CleanTitle(group); c.CustomGroup = g == c.Group ? null : g; });
    public void SetTags(string id, IEnumerable<string> tags) => Change(id, c => c.Tags = CleanTags(tags));
    public void Hide(string id) => Change(id, c => c.Hidden = true);

    public static List<string> CleanTags(IEnumerable<string>? tags) => (tags ?? Array.Empty<string>())
        .Select(t => MediaSource.CleanTitle(t) ?? "").Where(t => t.Length > 0)
        .Select(t => t.Length > MaxTagLength ? t[..MaxTagLength] : t).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTags).ToList();

    public void RemovePlaylist(string id) { if (Playlists.RemoveAll(p => p.Id == id) > 0) Dirty = true; }

    public void MarkPlayed(string url, DateTime utcNow)
    {
        foreach (var c in Visible.Where(c => c.Url == url || MediaSource.Same(c.Url, url))) { c.LastPlayedUtc = utcNow; Dirty = true; }
    }
}

public enum IptvSort { ChannelNumber, NameAscending, NameDescending, Group, RecentlyPlayed }
public enum IptvScope { All, Favorites, Recent, Playlist, Group }

public static class IptvQuery
{
    public static List<IptvChannel> Apply(IEnumerable<IptvChannel> channels, IptvScope scope, string? key, string? search, IptvSort sort)
    {
        var q = channels.Where(c => !c.Hidden && scope switch
        {
            IptvScope.Favorites => c.IsFavorite,
            IptvScope.Recent => c.LastPlayedUtc != null,
            IptvScope.Playlist => c.PlaylistId == key,
            IptvScope.Group => string.Equals(c.EffectiveGroup, key, StringComparison.OrdinalIgnoreCase),
            _ => true,
        });
        var s = (search ?? "").Trim();
        if (s.Length > 0)
        {
            bool Has(string? v) => v != null && v.Contains(s, StringComparison.OrdinalIgnoreCase);
            q = q.Where(c => Has(c.DisplayTitle) || Has(c.TvgName) || Has(c.TvgId) || Has(c.EffectiveGroup) || Has(c.ChannelNumber) || c.Tags.Any(Has) || Has(c.Host));
        }
        var name = StringComparer.CurrentCultureIgnoreCase;
        static double Number(IptvChannel c) => double.TryParse(c.ChannelNumber, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : double.MaxValue;
        return (sort switch
        {
            IptvSort.NameAscending => q.OrderBy(c => c.DisplayTitle, name),
            IptvSort.NameDescending => q.OrderByDescending(c => c.DisplayTitle, name),
            IptvSort.Group => q.OrderBy(c => c.EffectiveGroup == IptvChannel.Uncategorized).ThenBy(c => c.EffectiveGroup, name).ThenBy(c => c.DisplayTitle, name),
            IptvSort.RecentlyPlayed => q.OrderByDescending(c => c.LastPlayedUtc ?? DateTime.MinValue).ThenBy(c => c.DisplayTitle, name),
            _ => q.OrderBy(Number).ThenBy(c => c.DisplayTitle, name),
        }).ToList();
    }
}
