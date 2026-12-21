using System.Text.Json;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// epg/reminders.json: the watchlist and reminders, apart from settings and guide caches. Every change runs one at a time
/// against the one in-memory book and is written before the next starts, so an older write can never overwrite a newer one.
/// </summary>
public sealed class ReminderStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ProgrammeBook? _book;

    public ReminderStore(string dataDirectory) => _path = Path.Combine(dataDirectory, "epg", "reminders.json");

    private static List<T> Records<T>(JsonElement root, string name) where T : class
    {
        var list = new List<T>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in array.EnumerateArray())
            try { if (e.Deserialize<T>() is { } item) list.Add(item); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { }   // skip one bad record, keep the rest
        return list;
    }

    private async Task<ProgrammeBook> LoadAsync()
    {
        if (_book != null) return _book;
        return _book = await Task.Run(() =>
        {
            using var doc = SafeJsonFile.ReadFirstValid(_path);
            if (doc == null) return new ProgrammeBook();
            return new ProgrammeBook
            {
                Watchlist = Records<WatchlistEntry>(doc.RootElement, nameof(ProgrammeBook.Watchlist)),
                Reminders = Records<ProgrammeReminder>(doc.RootElement, nameof(ProgrammeBook.Reminders)),
            }.Sanitize();
        }).ConfigureAwait(false);
    }

    /// <summary>A private copy for reading.</summary>
    public async Task<ProgrammeBook> SnapshotAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return Copy(await LoadAsync().ConfigureAwait(false)); }
        finally { _gate.Release(); }
    }

    private static ProgrammeBook Copy(ProgrammeBook b) => JsonSerializer.Deserialize<ProgrammeBook>(JsonSerializer.Serialize(b))!;

    /// <summary>
    /// Runs one change. <paramref name="change"/> returns the result and whether anything needs saving.
    /// A change that throws is discarded. If only the write fails, the change stays in memory and <see cref="SaveFailed"/> is set.
    /// </summary>
    public async Task<T> UpdateAsync<T>(Func<ProgrammeBook, (T Result, bool Changed)> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var next = Copy(await LoadAsync().ConfigureAwait(false));
            var (result, changed) = change(next);
            if (!changed) return result;
            _book = next;
            try { await SafeJsonFile.WriteAtomicAsync(_path, JsonSerializer.Serialize(next)).ConfigureAwait(false); SaveFailed = false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveFailed = true; }
            return result;
        }
        finally { _gate.Release(); }
    }

    public bool SaveFailed { get; private set; }

    public Task UpdateAsync(Action<ProgrammeBook> change) => UpdateAsync(b => { change(b); return (true, true); });
}
