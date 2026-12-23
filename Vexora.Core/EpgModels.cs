using System.Text.Json.Serialization;
namespace Vexora.Core;

public sealed class EpgSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Guide";
    public string Location { get; set; } = "";          // local path or feed URL (may hold a token: never display it)
    public bool Enabled { get; set; } = true;
    public int RefreshHours { get; set; }               // 0 = scheduled refresh off (default)
    public DateTime? LastSuccessUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public string LastResult { get; set; } = "Not imported yet";
    public string? Fingerprint { get; set; }
    public int ChannelCount { get; set; }
    public int ProgrammeCount { get; set; }

    [JsonIgnore] public bool IsRemote => Location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || Location.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public string SafeLocation => ProtectedUrl.IsLocked(Location) ? ProtectedUrl.LockedName : !IsRemote ? Path.GetFileName(Location)
        : Uri.TryCreate(Location, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Host}/…" : "(invalid URL)";
    [JsonIgnore] public DateTime? NextRefreshUtc => IsRemote && Enabled && RefreshHours > 0 ? (LastAttemptUtc ?? DateTime.MinValue).AddHours(RefreshHours) : null;
}

public sealed record EpgText(string? Lang, string Value);
public sealed record EpgChannel(string Id, List<EpgText> Names, string? Icon, string? Url);

public sealed class EpgProgramme
{
    public string ChannelId { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime? StopUtc { get; set; }              // null = unknown, never invented
    public List<EpgText> Titles { get; set; } = new();
    public List<EpgText> SubTitles { get; set; } = new();
    public List<EpgText> Descriptions { get; set; } = new();
    public List<EpgText> Categories { get; set; } = new();
    public string? Date { get; set; }
    public string? Language { get; set; }
    public string? OriginalLanguage { get; set; }
    public string? Country { get; set; }
    public string? Episode { get; set; }
    public string? Rating { get; set; }
    public bool PreviouslyShown { get; set; }
    public bool Premiere { get; set; }
    public bool New { get; set; }
    public List<string> Directors { get; set; } = new();
    public List<string> Actors { get; set; } = new();

    /// <summary>The text in the preferred language, else the first supplied.</summary>
    public static string Pick(List<EpgText> list, string language) =>
        (list.FirstOrDefault(t => t.Lang != null && t.Lang.StartsWith(language, StringComparison.OrdinalIgnoreCase)) ?? list.FirstOrDefault())?.Value ?? "";
}

public sealed record EpgData(List<EpgChannel> Channels, List<EpgProgramme> Programmes, List<string> Warnings, int Skipped);
public sealed record EpgMapping(string IptvChannelId, string SourceId, string XmlTvId, DateTime CreatedUtc);
