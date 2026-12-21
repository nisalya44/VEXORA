using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>recording-library.json in the VEXORA data folder. Atomic writes with a backup.</summary>
public sealed class RecordingLibraryStore
{
    public const string FileName = "recording-library.json";
    private readonly string _path;
    public RecordingLibraryStore(string directory) => _path = Path.Combine(directory, FileName);

    public List<RecordingEntry> Load()
    {
        var list = new List<RecordingEntry>();
        using var doc = SafeJsonFile.ReadFirstValid(_path);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
            try
            {
                if (e.Deserialize<RecordingEntry>() is { Id: not null, Path: not null, Title: not null } r)
                    list.Add(r with { Channel = r.Channel ?? "", Programme = r.Programme ?? "", ScheduleId = r.ScheduleId ?? "" });
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
        return list;
    }

    public void Save(IReadOnlyList<RecordingEntry> items)
    {
        var json = JsonSerializer.Serialize(items);
        Task.Run(() => SafeJsonFile.WriteAtomicAsync(_path, json)).GetAwaiter().GetResult();
    }
}
