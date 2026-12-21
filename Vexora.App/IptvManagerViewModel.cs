using CommunityToolkit.Mvvm.ComponentModel;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public sealed record IptvNav(string Label, IptvScope Scope = IptvScope.All, string? Key = null, bool IsHeader = false);

public sealed record IptvRow(IptvChannel Channel, string PlaylistName)
{
    public string Title => Channel.DisplayTitle;
    public string Group => Channel.EffectiveGroup;
    public string Number => Channel.ChannelNumber ?? "";
    public string Protocol => Channel.Protocol;
    public string Initial => System.Globalization.StringInfo.GetNextTextElement(Title).ToUpperInvariant();
    public string Star => Channel.IsFavorite ? "★" : "";
    public string Sub => (Channel.Missing ? "Not in source file · " : "") + Group + " · " + Protocol;
    public string TvgId => Channel.TvgId ?? "Not provided";
    public string Logo => Channel.TvgLogo == null ? "Not provided" : "Listed in playlist (not downloaded)";
    public string Favorite => Channel.IsFavorite ? "Yes" : "No";
    public string Tags => Channel.Tags.Count == 0 ? "None" : string.Join(", ", Channel.Tags);
    public string SafeUrl => Channel.SafeUrl;
}

public partial class IptvManagerViewModel : ObservableObject
{
    private readonly IptvStore _store;
    private List<IptvPlaylist> _playlists = new();
    private bool _rebuilding;

    public IptvManagerViewModel(IptvStore store) => _store = store;

    [ObservableProperty] private List<IptvNav> nav = new();
    [ObservableProperty] private IptvNav? selectedNav;
    [ObservableProperty] private List<IptvRow> rows = new();
    [ObservableProperty] private string search = "";
    [ObservableProperty] private int sort;
    [ObservableProperty] private string status = "";

    public IReadOnlyList<IptvPlaylist> Playlists => _playlists;
    public event Action? Reloaded;

    partial void OnSelectedNavChanged(IptvNav? value) { if (!_rebuilding) Filter(); }
    partial void OnSortChanged(int value) => Filter();

    public async Task ReloadAsync()
    {
        _playlists = await _store.SnapshotAsync();
        var list = new List<IptvNav> { new("All Channels"), new("★ Favorites", IptvScope.Favorites), new("Recently Played", IptvScope.Recent) };
        if (_playlists.Count > 0) list.Add(new("IMPORTED PLAYLISTS", IsHeader: true));
        list.AddRange(_playlists.Select(p => new IptvNav($"{p.Name} ({p.ChannelCount})", IptvScope.Playlist, p.Id)));
        var groups = _playlists.SelectMany(p => p.Channels).Where(c => !c.Hidden)
            .GroupBy(c => c.EffectiveGroup, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key == IptvChannel.Uncategorized).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (groups.Count > 0) list.Add(new("CATEGORIES", IsHeader: true));
        list.AddRange(groups.Select(g => new IptvNav($"{g.Key} ({g.Count()})", IptvScope.Group, g.Key)));

        var old = SelectedNav;
        _rebuilding = true;
        Nav = list;
        SelectedNav = list.FirstOrDefault(n => !n.IsHeader && n.Scope == old?.Scope && n.Key == old?.Key) ?? list[0];
        _rebuilding = false;
        Filter();
        Reloaded?.Invoke();
    }

    public void Filter()
    {
        var names = _playlists.ToDictionary(p => p.Id, p => p.Name);
        var scope = SelectedNav?.Scope ?? IptvScope.All;
        var order = scope == IptvScope.Recent ? IptvSort.RecentlyPlayed : (IptvSort)Sort;
        Rows = IptvQuery.Apply(_playlists.SelectMany(p => p.Channels), scope, SelectedNav?.Key, Search, order)
            .Select(c => new IptvRow(c, names.GetValueOrDefault(c.PlaylistId, ""))).ToList();
        Status = Rows.Count == 0 ? (_playlists.Count == 0 ? "Import an M3U or M3U8 playlist to start" : "No matching channels") : $"{Rows.Count:N0} channel(s)";
    }

    /// <summary>Applies one catalogue change, saves it and reloads the view.</summary>
    public async Task<T> ChangeAsync<T>(Func<IptvCatalog, T> change)
    {
        var result = await _store.UpdateAsync(change);
        await ReloadAsync();
        if (_store.SaveError != null) Status = "Not saved: " + _store.SaveError;
        return result;
    }

    public Task ChangeAsync(Action<IptvCatalog> change) => ChangeAsync(c => { change(c); return true; });
}
