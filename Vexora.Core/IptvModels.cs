using System.Text.Json.Serialization;
namespace Vexora.Core;

public sealed class IptvChannel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PlaylistId { get; set; } = "";
    public string Url { get; set; } = "";              // exactly as imported; used for playback
    public string Title { get; set; } = "";
    public string? TvgId { get; set; }
    public string? TvgName { get; set; }
    public string? TvgLogo { get; set; }               // stored only, never downloaded
    public string? ChannelNumber { get; set; }
    public string? Group { get; set; }
    public string? Language { get; set; }
    public string? Country { get; set; }
    // the user's own decisions: a refresh never overwrites these
    public bool IsFavorite { get; set; }
    public string? CustomTitle { get; set; }
    public string? CustomGroup { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool Hidden { get; set; }                   // removed from the catalogue by the user
    public bool Missing { get; set; }                  // gone from the source file, kept because the user changed it
    public DateTime? LastPlayedUtc { get; set; }

    public const string Uncategorized = "Uncategorized";
    [JsonIgnore] public string DisplayTitle => CustomTitle ?? Title;
    [JsonIgnore] public string EffectiveGroup => CustomGroup ?? Group ?? Uncategorized;
    [JsonIgnore] public bool HasUserData => IsFavorite || CustomTitle != null || CustomGroup != null || Tags.Count > 0 || Hidden;
    [JsonIgnore] public string Protocol => ProtectedUrl.IsLocked(Url) ? "LOCKED" : MediaSource.IsNetwork(Url) ? Url[..Url.IndexOf(':')].ToUpperInvariant() : "FILE";

    /// <summary>Server only. Many providers put the user name and password in the URL path, so the path is never shown.</summary>
    [JsonIgnore]
    public string SafeUrl
    {
        get
        {
            if (ProtectedUrl.IsLocked(Url)) return ProtectedUrl.LockedName;
            if (!MediaSource.IsNetwork(Url)) return Path.GetFileName(Url);
            var u = new Uri(Url.Trim());
            return $"{u.Scheme}://{u.Host}{(u.IsDefaultPort || u.Port < 0 ? "" : ":" + u.Port)}/…";
        }
    }
    [JsonIgnore] public string Host => MediaSource.IsNetwork(Url) ? new Uri(Url.Trim()).Host : "";

    public M3uEntry ToM3uEntry() => new(Url, DisplayTitle, new IptvMeta(TvgId, TvgName, TvgLogo, CustomGroup ?? Group, ChannelNumber, Language, Country));
    public IptvChannel Clone() { var c = (IptvChannel)MemberwiseClone(); c.Tags = new List<string>(Tags); return c; }
}

public sealed class IptvPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Playlist";
    public string FilePath { get; set; } = "";
    public DateTime ImportedUtc { get; set; }
    public DateTime LastImportUtc { get; set; }
    public int ChannelCount { get; set; }              // channels currently visible
    public List<IptvChannel> Channels { get; set; } = new();
}

public sealed record IptvImportReport(string PlaylistId, int Added, int Updated, int Removed, int Skipped, int Duplicates, bool Truncated);
