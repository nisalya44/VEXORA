using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

/// <summary>Connects the library to the recorder, the folder watcher and the Recycle Bin. Lives on the UI thread.</summary>
public sealed class RecordingLibraryService : IDisposable
{
    private readonly RecordingController _recorder;
    private readonly Func<RecordingScheduler?> _scheduler;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private FileSystemWatcher? _watcher;
    private bool _disposed;
    public RecordingLibrary Library { get; }
    public string? SaveError { get; private set; }

    public RecordingLibraryService(string dataDirectory, RecordingController recorder, Func<RecordingScheduler?> scheduler)
    {
        _recorder = recorder; _scheduler = scheduler;
        var store = new RecordingLibraryStore(dataDirectory);
        Library = new RecordingLibrary(RecordingController.Folder, store.Load(), items =>
        {
            try { store.Save(items); SaveError = null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SaveError = "Recording details could not be saved."; }
        });
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };
        recorder.Changed += Observe;
        Refresh();
    }

    public void Refresh() { Library.Scan(); Watch(); }

    private void Observe()
    {
        var item = _recorder.Source == RecordingSource.Scheduled
            ? _scheduler()?.Items.FirstOrDefault(i => i.Status == ScheduleStatus.Recording) : null;
        Library.Observe(new RecorderSnapshot(_recorder.State, _recorder.FilePath, _recorder.Title, _recorder.StartedUtc, _recorder.Source,
            item?.ChannelTitle ?? "", item?.Title ?? "", item?.Id ?? ""), DateTime.UtcNow);
        Watch();     // the first recording creates the folder
    }

    private void Watch()
    {
        if (_watcher != null || _disposed || !Directory.Exists(RecordingController.Folder)) return;
        try
        {
            _watcher = new FileSystemWatcher(RecordingController.Folder, "*.ts") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size };
            _watcher.Created += OnFile; _watcher.Changed += OnFile; _watcher.Deleted += OnFile; _watcher.Renamed += OnFile;
            _watcher.Error += (_, _) => _ui.BeginInvoke(() => { _watcher?.Dispose(); _watcher = null; Queue(); });
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { _watcher?.Dispose(); _watcher = null; }
    }

    private void OnFile(object sender, FileSystemEventArgs e) => _ui.BeginInvoke(Queue);
    // not restarted while pending, so a growing file cannot postpone the scan forever
    private void Queue() { if (!_disposed && !_debounce.IsEnabled) _debounce.Start(); }

    public List<string> Delete(IEnumerable<string> ids) => Library.Delete(ids, Recycle);

    public void Dispose()
    {
        _disposed = true;
        _recorder.Changed -= Observe;
        _debounce.Stop(); _watcher?.Dispose(); _watcher = null;
        Library.Close(DateTime.UtcNow);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOp
    {
        public IntPtr Window; public uint Func; public string From; public string? To;
        public ushort Flags; public int Aborted; public IntPtr Mappings; public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref FileOp op);

    private static bool Recycle(string path)
    {
        // delete (3) with undo; Windows must warn first if the file cannot go to the Recycle Bin
        var op = new FileOp { Func = 3, From = path + "\0\0", Flags = 0x40 | 0x10 | 0x4 | 0x4000 };
        return SHFileOperationW(ref op) == 0 && op.Aborted == 0 && !File.Exists(path);
    }
}
