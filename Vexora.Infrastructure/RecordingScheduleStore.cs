using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>recording-schedules.json in the VEXORA data folder. Atomic writes with a backup; no stream URLs.</summary>
public sealed class RecordingScheduleStore
{
    private readonly string _path;
    public RecordingScheduleStore(string directory) => _path = Path.Combine(directory, "recording-schedules.json");

    public List<ScheduledRecording> Load()
    {
        var list = new List<ScheduledRecording>();
        using var doc = SafeJsonFile.ReadFirstValid(_path);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
            try
            {
                if (e.Deserialize<ScheduledRecording>() is { Id: not null, SourceId: not null, XmlTvId: not null, ChannelId: not null } r
                    && r.StopUtc > r.StartUtc) list.Add(r);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }   // skip one bad record
        return list;
    }

    public void Save(IReadOnlyList<ScheduledRecording> items)
    {
        var json = JsonSerializer.Serialize(items);
        // off the caller's context, so waiting on the UI thread cannot deadlock
        Task.Run(() => SafeJsonFile.WriteAtomicAsync(_path, json)).GetAwaiter().GetResult();
    }
}
