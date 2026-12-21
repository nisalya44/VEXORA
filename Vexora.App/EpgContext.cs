using System.IO;
using System.Windows;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

public sealed record GuideRow(IptvChannel Channel, EpgKey? Key, EpgMatchKind Kind, string PlaylistId);
public sealed record GuideSnapshot(List<GuideRow> Rows, EpgSchedule Schedule, List<IptvPlaylist> Playlists,
    List<(string SourceId, EpgData Data)> Guides);

/// <summary>Joins the IPTV catalogue with the guide, off the UI thread, and caches the result until either changes.</summary>
public sealed class EpgContext
{
    private Task<GuideSnapshot>? _snapshot;
    public EpgContext(EpgStore store, IptvStore iptv)
    {
        Store = store; Iptv = iptv;
        store.Changed += () => Application.Current?.Dispatcher.BeginInvoke(Invalidate);
    }

    public EpgStore Store { get; }
    public IptvStore Iptv { get; }
    public ReminderService? Reminders { get; set; }
    public RecordingSchedules? Recordings { get; set; }
    public event Action? Changed;
    public void Invalidate() { _snapshot = null; Changed?.Invoke(); }

    public Task<GuideSnapshot> GetAsync() => _snapshot is { IsFaulted: false } t ? t : _snapshot = BuildAsync();

    private async Task<GuideSnapshot> BuildAsync()
    {
        await Store.LoadAsync();
        var playlists = await Iptv.SnapshotAsync();
        return await Task.Run(() =>
        {
            var channels = IptvQuery.Apply(playlists.SelectMany(p => p.Channels), IptvScope.All, null, null, IptvSort.ChannelNumber);
            var guides = Store.EnabledData();
            var matches = EpgMatcher.Match(channels, guides.Select(g => (g.SourceId, g.Data.Channels)).ToList(), Store.Mappings);
            var rows = channels.Select(c => new GuideRow(c, matches[c.Id].Key, matches[c.Id].Kind, c.PlaylistId)).ToList();
            return new GuideSnapshot(rows, new EpgSchedule(guides), playlists, guides);
        });
    }
}
