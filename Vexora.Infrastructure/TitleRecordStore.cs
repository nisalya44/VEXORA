using System.Text.Json;
using Vexora.Core;

namespace Vexora.Infrastructure;

/// <summary>Watched state and corrections in their own file, written atomically with a backup.</summary>
public class TitleRecordStore(string file)
{
    public Dictionary<string, TitleRecord> Load()
    {
        foreach (var candidate in new[] { file, file + ".bak" })
        {
            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, TitleRecord>>(File.ReadAllText(candidate));
                if (data is not null)
                    return new(data.Where(p => p.Value is not null), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    public void MarkWatched(string path)
    {
        var records = Load();
        if (!records.TryGetValue(path, out var record)) records[path] = record = new();
        if (record.Watched) return;
        record.Watched = true;
        record.WatchedAt = DateTime.UtcNow;
        Save(records);
    }

    public void Save(IReadOnlyDictionary<string, TitleRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(records));
        // Only back up a readable primary, so a damaged file never replaces a good backup.
        if (File.Exists(file))
        {
            try { using var _ = JsonDocument.Parse(File.ReadAllText(file)); File.Copy(file, file + ".bak", true); }
            catch (JsonException) { }
        }
        File.Move(temp, file, true);
    }
}
