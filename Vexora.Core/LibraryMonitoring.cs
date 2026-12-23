namespace Vexora.Core;

// Phase 7J: the pure parts of automatic folder monitoring (event batching and single-flight scanning). No disk, no WPF.

/// <summary>
/// Turns a storm of change events into one callback: it fires after <c>quiet</c> without events, but never later than
/// <c>maxWait</c> after the first one, so a long copy cannot postpone the update forever. Thread-safe.
/// </summary>
public sealed class ChangeBatcher : IDisposable
{
    public static readonly TimeSpan DefaultQuiet = TimeSpan.FromSeconds(1.75), DefaultMaxWait = TimeSpan.FromSeconds(20);

    private readonly object _sync = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _quiet, _maxWait;
    private readonly Action _fire;
    private readonly ITimer _timer;
    private DateTimeOffset? _first;
    private DateTimeOffset _due;
    private bool _disposed;

    public ChangeBatcher(Action fire, TimeProvider? time = null, TimeSpan? quiet = null, TimeSpan? maxWait = null)
    {
        _fire = fire; _time = time ?? TimeProvider.System;
        _quiet = quiet ?? DefaultQuiet; _maxWait = maxWait ?? DefaultMaxWait;
        _timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Signal()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            _first ??= now;
            var left = _first.Value + _maxWait - now;
            Arm(now, left < _quiet ? left : _quiet);
        }
    }

    /// <summary>Asks for a callback after a delay (used to retry work a cancelled scan left undone). An earlier pending batch wins.</summary>
    public void Schedule(TimeSpan delay)
    {
        lock (_sync)
        {
            if (_disposed || _first != null) return;
            var now = _time.GetUtcNow();
            _first = now;
            Arm(now, delay);
        }
    }

    private void Arm(DateTimeOffset now, TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _due = now + delay;
        _timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    public void Cancel()
    {
        lock (_sync) { _first = null; if (!_disposed) _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
    }

    private void OnTimer()
    {
        lock (_sync)
        {
            if (_disposed || _first == null) return;
            var early = _due - _time.GetUtcNow();
            if (early > TimeSpan.FromMilliseconds(50)) { _timer.Change(early, Timeout.InfiniteTimeSpan); return; }   // a stale callback
            _first = null;
        }
        _fire();
    }

    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; _first = null; }
        _timer.Dispose();
    }
}

/// <summary>
/// Never runs two scans at once. Any number of requests made while a scan runs result in exactly one follow-up scan.
/// The follow-up runs on the same synchronization context as the first scan (the UI thread in the app).
/// </summary>
public sealed class ScanCoordinator
{
    private readonly object _sync = new();
    private readonly Func<CancellationToken, Task> _scan;
    private TaskCompletionSource? _idle;
    private CancellationTokenSource? _cts;
    private bool _pending;

    public ScanCoordinator(Func<CancellationToken, Task> scan) => _scan = scan;

    public bool IsRunning { get { lock (_sync) return _idle != null; } }

    /// <summary>Starts a scan, or notes that another one is needed. The task completes when no scan is running any more.</summary>
    public Task RequestAsync()
    {
        TaskCompletionSource idle;
        lock (_sync)
        {
            if (_idle != null) { _pending = true; return _idle.Task; }
            idle = _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = RunAsync(idle);
        return idle.Task;
    }

    private async Task RunAsync(TaskCompletionSource idle)
    {
        Exception? error = null;
        while (true)
        {
            var cts = new CancellationTokenSource();
            lock (_sync) { _cts = cts; _pending = false; }
            try { await _scan(cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex; }
            lock (_sync)
            {
                _cts = null;
                bool again = _pending && !cts.IsCancellationRequested && error == null;
                cts.Dispose();
                if (again) continue;                 // decided under the lock, so a request can never slip between
                _pending = false; _idle = null;
                break;
            }
        }
        if (error == null) idle.SetResult(); else idle.SetException(error);
    }

    /// <summary>Forgets the follow-up (monitoring was switched off).</summary>
    public void ClearPending() { lock (_sync) _pending = false; }

    public void Cancel() { lock (_sync) _cts?.Cancel(); }

    public async Task StopAsync()
    {
        Task? running;
        lock (_sync) { _cts?.Cancel(); _pending = false; running = _idle?.Task; }
        if (running != null) try { await running; } catch { }
    }
}
