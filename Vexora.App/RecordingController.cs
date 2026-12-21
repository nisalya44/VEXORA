using System.IO;
using System.Windows.Threading;
using Vexora.Core;
namespace Vexora.App;

/// <summary>One manual recording at a time. Owned by the main window, so closing the IPTV manager keeps recording.</summary>
public sealed class RecordingController : IRecorder, IDisposable
{
    private const long MinStart = 1L << 30, Reserve = 512L << 20;
    private readonly IRecordingEngine _engine;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string _path = "";
    private DateTime _started;
    private TimeSpan? _limit;
    private long _lastBytes;
    private DateTime _lastGrowth;

    public RecordingState State { get; private set; }
    public string Status { get; private set; } = "";
    public event Action? Changed;
    public int Session { get; private set; }
    public string FilePath => _path;
    public string Title { get; private set; } = "";
    public DateTime StartedUtc => _started;
    public RecordingSource Source { get; private set; }
    public bool TryStart(string url, string title)
    {
        if (Busy) return false;
        Start(url, title, null, RecordingSource.Scheduled);      // only the scheduler uses TryStart
        return State == RecordingState.Recording;
    }
    public Task StopAsync() => Stop();
    public bool Busy => State is RecordingState.Recording or RecordingState.Finalizing;
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "VEXORA", "Recordings");

    public RecordingController(IRecordingEngine engine) { _engine = engine; _timer.Tick += async (_, _) => await Tick(); }

    public void Start(string url, string title, TimeSpan? limit, RecordingSource source = RecordingSource.Manual)
    {
        if (Busy) { Set(State, "A recording is already running. Stop it first."); return; }
        if (!MediaSource.IsNetwork(url)) { Set(State, "Only network streams can be recorded."); return; }
        try
        {
            Directory.CreateDirectory(Folder);
            if (Free() < MinStart) { Set(State, "Less than 1 GB free: recording not started."); return; }
            Title = title; Source = source;
            _path = RecordingOutput.UniquePath(Folder, title, DateTime.Now);
            _started = _lastGrowth = DateTime.UtcNow; _limit = limit; _lastBytes = 0;
            if (!_engine.Start(url, _path)) { _engine.Stop(); Set(RecordingState.Failed, "The engine could not start recording."); return; }
            _timer.Start();
            Session++;
            Set(RecordingState.Recording, "Connecting…");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Set(RecordingState.Failed, "Cannot write to the recordings folder."); }
    }

    private long Free() => new DriveInfo(Path.GetPathRoot(Folder)!).AvailableFreeSpace;
    private long Size() => File.Exists(_path) ? new FileInfo(_path).Length : 0;

    private async Task Tick()
    {
        if (State != RecordingState.Recording) return;
        try
        {
            var now = DateTime.UtcNow;
            long bytes = Size();
            if (bytes > _lastBytes) { _lastBytes = bytes; _lastGrowth = now; }
            if (_engine.Failed) await Stop(RecordingState.Interrupted, "The stream ended or the provider refused the connection.");
            else if (now - _lastGrowth > TimeSpan.FromSeconds(30)) await Stop(RecordingState.Interrupted, "No data for 30 seconds.");
            else if (Free() < Reserve) await Stop(RecordingState.Interrupted, "Disk space is low.");
            else if (_limit is { } l && now - _started >= l) await Stop();
            else Set(State, $"● REC {now - _started:hh\\:mm\\:ss}  {bytes / 1048576.0:F1} MB");
        }
        catch (IOException) { await Stop(RecordingState.Interrupted, "Disk error."); }
    }

    public async Task Stop(RecordingState result = RecordingState.Completed, string reason = "")
    {
        if (State != RecordingState.Recording) return;
        _timer.Stop();
        Set(RecordingState.Finalizing, "Finalizing…");
        await Task.Run(_engine.Stop);          // never block the UI thread
        Finish(result, reason);
    }

    private void Finish(RecordingState result, string reason)
    {
        bool empty = Size() == 0;
        if (empty) result = RecordingState.Failed;
        Set(result, $"{result}. {reason} {(empty ? "No data was recorded." : "Saved " + Path.GetFileName(_path))}".Replace("  ", " "));
    }

    private void Set(RecordingState state, string status) { State = state; Status = status; Changed?.Invoke(); }

    public void Dispose()            // app shutdown: must run before the shared LibVLC is disposed
    {
        _timer.Stop(); Changed = null;
        _engine.Dispose();
    }
}
