using System.Text.Json;
using System.Text.Json.Serialization;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>conversion-profiles.json in the VEXORA data folder. Atomic writes with a backup.</summary>
public sealed class EncodingProfileStore : IEncodingProfileStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly string _path;
    public EncodingProfileStore(string directory) => _path = Path.Combine(directory, "conversion-profiles.json");

    public List<EncodingProfile> Load()
    {
        var list = new List<EncodingProfile>();
        using var doc = SafeJsonFile.ReadFirstValid(_path);
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
            try { if (e.Deserialize<EncodingProfile>(Options) is { } p) list.Add(p); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }
        return list;
    }

    public void Save(IReadOnlyList<EncodingProfile> profiles)
    {
        var json = JsonSerializer.Serialize(profiles, Options);
        Task.Run(() => SafeJsonFile.WriteAtomicAsync(_path, json)).GetAwaiter().GetResult();
    }
}
