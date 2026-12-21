using System.Text.Json;
using System.Text.Json.Serialization;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>conversion-queue.json in the VEXORA data folder. Atomic writes with a backup.</summary>
public sealed class ConversionQueueStore : IConversionQueueStore
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly string _path;
    public ConversionQueueStore(string directory) => _path = Path.Combine(directory, "conversion-queue.json");

    public List<ConversionJob> Load()
    {
        var list = new List<ConversionJob>();
        using var doc = SafeJsonFile.ReadFirstValid(_path);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
            try { if (e.Deserialize<ConversionJob>(Options) is { } job) list.Add(job); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }   // skip one bad record
        return list;
    }

    public void Save(IReadOnlyList<ConversionJob> jobs)
    {
        var json = JsonSerializer.Serialize(jobs, Options);
        Task.Run(() => SafeJsonFile.WriteAtomicAsync(_path, json)).GetAwaiter().GetResult();
    }
}
