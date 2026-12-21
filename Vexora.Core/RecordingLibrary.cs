using System.Globalization;
using System.Text.RegularExpressions;
namespace Vexora.Core;

public enum RecordingStatus { Recording, Completed, Failed, Interrupted }
public enum RecordingSource { Unknown, Manual, Scheduled }
public enum RecordingSort { Newest, Oldest, Title, Largest }

/// <summary>One file in the recordings library. No stream URL is ever stored.</summary>
public sealed record RecordingEntry(string Id, string Path, string Title, string Channel, string Programme, string ScheduleId,
    DateTime StartUtc, DateTime? EndUtc, long Bytes, double? DurationSeconds, RecordingStatus Status, RecordingSource Source,
    bool Inferred, bool Missing = false);

/// <summary>What the recorder reports right now.</summary>
public sealed record RecorderSnapshot(RecordingState State, string Path, string Title, DateTime StartUtc, RecordingSource Source,
    string Channel = "", string Programme = "", string ScheduleId = "");

/// <summary>Rules of the recordings library. Not thread safe: use from one thread.</summary>
public sealed class RecordingLibrary
{
    private readonly string _folder;
    private readonly Action<IReadOnlyList<RecordingEntry>> _save;
    private readonly List<RecordingEntry> _items = new();
    public event Action? Changed;
    public IReadOnlyList<RecordingEntry> Items => _items;

    public RecordingLibrary(string folder, IEnumerable<RecordingEntry> saved, Action<IReadOnlyList<RecordingEntry>> save)
    {
        _folder = System.IO.Path.GetFullPath(folder); _save = save;
        foreach (var e in saved)     // anything still "Recording" at load means VEXORA stopped unexpectedly
            if (IndexOf(e.Path) < 0)
                _items.Add(e.Status == RecordingStatus.Recording ? e with { Status = RecordingStatus.Interrupted } : e);
    }

    private int IndexOf(string path) => _items.FindIndex(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
    private static long Length(string path) { try { var f = new FileInfo(path); return f.Exists ? f.Length : -1; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return -1; } }

    /// <summary>A .ts file directly or deeper inside the recordings folder, and not a link.</summary>
    public bool Owns(string path)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            if (!full.StartsWith(_folder.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            if (!full.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return false;
            return !File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    public void Observe(RecorderSnapshot s, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(s.Path) || s.State is RecordingState.Idle or RecordingState.Finalizing) return;
        int i = IndexOf(s.Path);
        long bytes = Math.Max(0, Length(s.Path));
        if (s.State == RecordingState.Recording)
        {
            var title = s.Title.Contains("://") ? "Recording" : s.Title;
            var channel = s.Channel.Length > 0 ? s.Channel : s.Source == RecordingSource.Manual ? title : "";
            var next = new RecordingEntry(i < 0 ? Guid.NewGuid().ToString("N") : _items[i].Id, s.Path, title, channel, s.Programme, s.ScheduleId,
                s.StartUtc, null, bytes, Math.Max(0, (nowUtc - s.StartUtc).TotalSeconds), RecordingStatus.Recording, s.Source, false);
            if (i < 0) { _items.Add(next); Commit(); return; }
            var old = _items[i];
            if (old.Status != RecordingStatus.Recording) return;
            bool learned = old.ScheduleId.Length == 0 && next.ScheduleId.Length > 0;
            _items[i] = learned ? next : next with { Channel = old.Channel, Programme = old.Programme, ScheduleId = old.ScheduleId };
            if (learned) Commit(); else Changed?.Invoke();       // size ticks are not written to disk
        }
        else if (i >= 0 && _items[i].Status == RecordingStatus.Recording)
        {
            var status = s.State == RecordingState.Completed ? RecordingStatus.Completed
                : s.State == RecordingState.Interrupted ? RecordingStatus.Interrupted : RecordingStatus.Failed;
            Finish(i, status, bytes, nowUtc); Commit();
        }
    }

    /// <summary>Application shutdown while recording.</summary>
    public void Close(DateTime nowUtc)
    {
        bool any = false;
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].Status == RecordingStatus.Recording)
            { Finish(i, RecordingStatus.Interrupted, Math.Max(0, Length(_items[i].Path)), nowUtc); any = true; }
        if (any) Commit();
    }

    private void Finish(int i, RecordingStatus status, long bytes, DateTime now) => _items[i] = _items[i] with
    { Status = status, Bytes = bytes, EndUtc = now, DurationSeconds = Math.Max(0, (now - _items[i].StartUtc).TotalSeconds) };

    /// <summary>Registers unknown files and refreshes size and missing flags. Never deletes anything.</summary>
    public void Scan()
    {
        bool changed = false;
        for (int i = 0; i < _items.Count; i++)
        {
            var e = _items[i];
            long n = Length(e.Path);
            // the recorder creates its file a moment after starting, so an active entry is never "missing"
            var next = e with { Missing = n < 0 && e.Status != RecordingStatus.Recording, Bytes = n < 0 ? e.Bytes : n };
            if (next != e) { _items[i] = next; changed = true; }
        }
        try
        {
            if (Directory.Exists(_folder))
                foreach (var path in Directory.EnumerateFiles(_folder, "*.ts"))
                    if (IndexOf(path) < 0 && Owns(path) && Length(path) is var n && n >= 0) { _items.Add(Discovered(path, n)); changed = true; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (changed) Commit();
    }

    private static RecordingEntry Discovered(string path, long bytes)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var title = name; DateTime start = File.GetLastWriteTimeUtc(path);
        var m = Regex.Match(name, @"^(.*)_(\d{8}_\d{6})(_\d+)?$");
        if (m.Success && DateTime.TryParseExact(m.Groups[2].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var t))
        { title = m.Groups[1].Value; start = t; }
        return new(Guid.NewGuid().ToString("N"), path, title, "", "", "", start, null, bytes, null,
            bytes == 0 ? RecordingStatus.Failed : RecordingStatus.Completed, RecordingSource.Unknown, true);
    }

    /// <summary><paramref name="recycle"/> returns true once the file is gone. Returns a message for each file that stayed.</summary>
    public List<string> Delete(IEnumerable<string> ids, Func<string, bool> recycle)
    {
        var errors = new List<string>(); bool changed = false;
        foreach (var id in ids.ToList())
        {
            if (_items.FirstOrDefault(x => x.Id == id) is not { } e) continue;
            var name = System.IO.Path.GetFileName(e.Path);
            if (e.Status == RecordingStatus.Recording) { errors.Add(name + ": still recording. Stop it first."); continue; }
            if (File.Exists(e.Path))
            {
                if (!Owns(e.Path)) { errors.Add(name + ": outside the recordings folder."); continue; }
                bool gone;
                try { gone = recycle(e.Path); } catch (Exception) { gone = false; }
                if (!gone) { errors.Add(name + ": could not be moved to the Recycle Bin."); continue; }
            }
            _items.Remove(e); changed = true;       // a missing file only loses its library entry
        }
        if (changed) Commit();
        return errors;
    }

    /// <summary><paramref name="filter"/> is a status name, "Missing", or null for everything.</summary>
    public static IEnumerable<RecordingEntry> Query(IEnumerable<RecordingEntry> items, string? search, string? filter, RecordingSort sort)
    {
        var q = items.Where(i => string.IsNullOrWhiteSpace(search) || i.Title.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
        if (filter == "Missing") q = q.Where(i => i.Missing);
        else if (Enum.TryParse<RecordingStatus>(filter, out var s)) q = q.Where(i => !i.Missing && i.Status == s);
        return sort switch
        {
            RecordingSort.Oldest => q.OrderBy(i => i.StartUtc),
            RecordingSort.Title => q.OrderBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase),
            RecordingSort.Largest => q.OrderByDescending(i => i.Bytes),
            _ => q.OrderByDescending(i => i.StartUtc),
        };
    }

    private void Commit() { _save(_items); Changed?.Invoke(); }
}
