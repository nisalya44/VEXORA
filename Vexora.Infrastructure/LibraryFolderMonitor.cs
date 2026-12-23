using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>Watches one folder until disposed.</summary>
public delegate IDisposable FolderWatcherFactory(string folder, bool recursive, Action<FolderChange> changed, Action<Exception> failed);

/// <summary>One file system event. <see cref="OldPath"/> is only set for renames.</summary>
public sealed record FolderChange(string Path, bool IsDirectory, string? OldPath = null);

public sealed record MonitorStatus(int Watching, IReadOnlyList<string> Unavailable);

/// <summary>
/// Watches the configured library folders (and nothing else) and raises <see cref="Changed"/> once per batch of relevant events.
/// It never scans or touches files itself. A light check every 30 seconds notices folders that vanished or came back;
/// it only asks whether each configured folder exists.
/// </summary>
public sealed class LibraryFolderMonitor : IDisposable
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30), MaxBackoff = TimeSpan.FromMinutes(10);

    private sealed class Root
    {
        public IDisposable? Watcher;
        public bool Available, Seen;
        public int Failures;
        public DateTimeOffset RetryAt;
    }

    private readonly object _sync = new();                 // guards _roots and the watchers
    private readonly Dictionary<string, Root> _roots = new(LibraryRules.PathComparer);
    private readonly FolderWatcherFactory _factory;
    private readonly Func<string, bool> _exists;
    private readonly TimeProvider _time;
    private readonly ChangeBatcher _batcher;
    private readonly ITimer _check;
    private volatile Config _config = new(Array.Empty<string>(), new ScanOptions());
    private volatile bool _disposed;
    private MonitorStatus _status = new(0, Array.Empty<string>());

    private sealed record Config(string[] Folders, ScanOptions Options);

    /// <summary>Raised on a worker thread after a batch of changes.</summary>
    public event Action? Changed;
    /// <summary>Raised on a worker thread when the watched or unavailable folders change.</summary>
    public event Action<MonitorStatus>? StatusChanged;

    public LibraryFolderMonitor(FolderWatcherFactory? factory = null, TimeProvider? time = null, Func<string, bool>? folderExists = null,
        TimeSpan? quiet = null, TimeSpan? maxWait = null)
    {
        _factory = factory ?? FileSystemFolderWatcher.Create;
        _exists = folderExists ?? Directory.Exists;
        _time = time ?? TimeProvider.System;
        _batcher = new ChangeBatcher(() => { if (!_disposed) Changed?.Invoke(); }, _time, quiet, maxWait);
        _check = _time.CreateTimer(_ => CheckNow(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public MonitorStatus Status => _status;

    /// <summary>Sets what to watch; an empty list stops everything. Registration happens off the calling thread.</summary>
    public Task ConfigureAsync(IEnumerable<string> folders, ScanOptions options)
    {
        if (_disposed) return Task.CompletedTask;
        var list = folders.Select(f => Path.TrimEndingDirectorySeparator(LibraryRules.Key(f))).Where(f => f.Length > 0).Distinct(LibraryRules.PathComparer).ToArray();
        _config = new Config(list, options);
        if (list.Length == 0) _batcher.Cancel();
        _check.Change(list.Length == 0 ? Timeout.InfiniteTimeSpan : CheckInterval, list.Length == 0 ? Timeout.InfiniteTimeSpan : CheckInterval);
        return Task.Run(Sync);
    }

    /// <summary>Drops the batch that is waiting: the caller is about to scan and that scan covers it.</summary>
    public void CancelPending() => _batcher.Cancel();
    public void RequestLater(TimeSpan delay) { if (_config.Folders.Length > 0) _batcher.Schedule(delay); }

    /// <summary>Looks for folders that vanished or came back. Skips the turn if a check is already running.</summary>
    public void CheckNow()
    {
        if (_disposed || !Monitor.TryEnter(_sync)) return;
        try { Sync(); }
        finally { Monitor.Exit(_sync); }
    }

    private bool _recursive = true;                        // how the current watchers were registered

    private void Sync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var config = _config;
            bool recursive = config.Options.IncludeSubfolders;
            if (recursive != _recursive) { foreach (var r in _roots.Values) Stop(r); _recursive = recursive; }

            foreach (var gone in _roots.Keys.Where(k => !config.Folders.Contains(k, LibraryRules.PathComparer)).ToList())
            {
                Stop(_roots[gone]); _roots.Remove(gone);
            }

            bool rescan = false;
            foreach (var folder in config.Folders)
            {
                if (!_roots.TryGetValue(folder, out var root)) _roots[folder] = root = new Root();
                bool there = Safe(folder);
                if (root.Seen && there != root.Available) { rescan = true; if (there) { root.Failures = 0; root.RetryAt = default; } }
                root.Available = there; root.Seen = true;
                if (!there) Stop(root);
            }

            // With subfolders included, a folder inside another watched folder is already covered.
            var available = config.Folders.Where(f => _roots[f].Available).ToList();
            foreach (var folder in available)
            {
                var root = _roots[folder];
                if (recursive && available.Any(o => !LibraryRules.PathComparer.Equals(o, folder) && LibraryRules.IsUnder(folder, o, true))) { Stop(root); continue; }
                if (root.Watcher != null || _time.GetUtcNow() < root.RetryAt) continue;
                try
                {
                    bool recovered = root.Failures > 0;
                    IDisposable? created = null;
                    created = _factory(folder, recursive, OnChange, ex => OnFailed(folder, ex));
                    root.Watcher = created;
                    if (recovered) rescan = true;
                }
                catch (Exception) { BackOff(root); }
            }

            Publish();
            if (rescan && !_disposed) _batcher.Signal();
        }
    }

    private bool Safe(string folder) { try { return _exists(folder); } catch { return false; } }

    private void BackOff(Root r)
    {
        r.Failures = Math.Min(r.Failures + 1, 10);
        var wait = TimeSpan.FromSeconds(CheckInterval.TotalSeconds * Math.Pow(2, r.Failures - 1));
        r.RetryAt = _time.GetUtcNow() + (wait > MaxBackoff ? MaxBackoff : wait);
    }

    private void OnChange(FolderChange change)
    {
        if (_disposed) return;
        var options = _config.Options;
        bool relevant = change.IsDirectory
            || MediaScanner.IsMediaFile(change.Path, options)
            || change.OldPath != null && MediaScanner.IsMediaFile(change.OldPath, options);
        if (relevant) _batcher.Signal();
    }

    private void OnFailed(string folder, Exception error)
    {
        if (_disposed) return;
        _batcher.Signal();                                    // events may have been lost: reconcile
        if (error is InternalBufferOverflowException) return; // the watcher itself keeps working
        Task.Run(() =>                                        // never dispose a watcher from inside its own callback
        {
            lock (_sync)
            {
                if (_disposed || !_roots.TryGetValue(folder, out var root)) return;
                Stop(root); BackOff(root); Publish();
            }
        });
    }

    private void Publish()
    {
        var bad = _config.Folders.Where(f => _roots.TryGetValue(f, out var r) && (!r.Available || r.Failures > 0 && r.Watcher == null)).ToList();
        var next = new MonitorStatus(_config.Folders.Length - bad.Count, bad);
        if (next.Watching == _status.Watching && next.Unavailable.SequenceEqual(_status.Unavailable)) return;
        _status = next;
        StatusChanged?.Invoke(next);
    }

    private static void Stop(Root r) { try { r.Watcher?.Dispose(); } catch { } r.Watcher = null; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _check.Dispose(); _batcher.Dispose();
        // A registration stuck on a dead network path must not hang shutdown; it sees _disposed and cleans up itself.
        if (!Monitor.TryEnter(_sync, TimeSpan.FromSeconds(2))) { Task.Run(() => { lock (_sync) StopAll(); }); return; }
        try { StopAll(); }
        finally { Monitor.Exit(_sync); }
    }

    private void StopAll() { foreach (var r in _roots.Values) Stop(r); _roots.Clear(); }
}

/// <summary>
/// The real watcher: one <see cref="FileSystemWatcher"/> for files and, when subfolders are included, one for folder names,
/// so a deleted or renamed folder is recognised even when its name looks like a file name.
/// </summary>
public sealed class FileSystemFolderWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = new();
    private volatile bool _disposed;

    public static IDisposable Create(string folder, bool recursive, Action<FolderChange> changed, Action<Exception> failed)
    {
        var w = new FileSystemFolderWatcher();
        try
        {
            w.Add(folder, recursive, false, NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size, changed, failed);
            if (recursive) w.Add(folder, true, true, NotifyFilters.DirectoryName, changed, failed);
            return w;
        }
        catch { w.Dispose(); throw; }
    }

    private void Add(string folder, bool recursive, bool directories, NotifyFilters filter, Action<FolderChange> changed, Action<Exception> failed)
    {
        var f = new FileSystemWatcher(folder) { IncludeSubdirectories = recursive, NotifyFilter = filter, InternalBufferSize = 64 * 1024 };
        _watchers.Add(f);
        FileSystemEventHandler on = (_, e) => { if (!_disposed) changed(new FolderChange(e.FullPath, directories)); };
        f.Created += on; f.Deleted += on;
        if (!directories) f.Changed += on;
        f.Renamed += (_, e) => { if (!_disposed) changed(new FolderChange(e.FullPath, directories, e.OldFullPath)); };
        f.Error += (_, e) => { if (!_disposed) failed(e.GetException()); };
        f.EnableRaisingEvents = true;
    }

    public void Dispose()
    {
        _disposed = true;                               // the handlers go quiet first, then the watchers are released with them
        foreach (var f in _watchers) { try { f.EnableRaisingEvents = false; f.Dispose(); } catch { } }
        _watchers.Clear();
    }
}
