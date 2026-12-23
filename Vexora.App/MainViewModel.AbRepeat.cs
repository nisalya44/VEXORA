using Vexora.Core;
namespace Vexora.App;

// Phase 7H: A-B repeat. Uses the running player only; loop points are never written to settings, resume or bookmarks.
public partial class MainViewModel
{
    private readonly AbRepeat _ab = new();

    public long LoopStartMs => _ab.A ?? -1;
    public long LoopEndMs => _ab.B ?? -1;
    public string LoopText => _ab.A is not long a ? ""
        : _ab.B is long b ? $"A-B loop  {Format(a)} - {Format(b)}" : $"A {Format(a)}  (set B)";
    public string LoopStatus => LoopText.Length > 0 ? LoopText : "A-B repeat: off";

    private bool CanLoop => HasLoadedMedia && CanSeek && _player.IsSeekable && _player.Length > 0;

    public void SetLoopA() => SetLoopPoint(setA: true);
    public void SetLoopB() => SetLoopPoint(setA: false);

    /// <summary>The single control bar button: A, then B, then off.</summary>
    public void CycleLoop()
    {
        if (_ab.Active) ClearLoop();
        else if (_ab.A == null) SetLoopA();
        else SetLoopB();
    }

    private void SetLoopPoint(bool setA)
    {
        if (!CanLoop) { Status = "A-B repeat is unavailable: play a file or a seekable stream (not live)"; return; }
        var result = setA ? _ab.SetA(_player.Time, _player.Length) : _ab.SetB(_player.Time, _player.Length);
        Status = result switch
        {
            AbResult.ASet when _ab.Active => "A moved. Loop active",
            AbResult.ASet => "A point set at " + Format(_ab.A!.Value),
            AbResult.BSet => "B point set at " + Format(_ab.B!.Value) + ". Loop active",
            AbResult.NeedsA => "Set the A point first",
            AbResult.BeforeA => setA ? "Invalid range: A must be before B" : "Invalid range: B must be after A",
            _ => "Invalid range: the loop must be at least 1 second long",
        };
        LoopChanged();
    }

    public void ClearLoop()
    {
        if (!_ab.Clear()) { Status = "No A-B loop to clear"; return; }
        Status = "Loop cleared";
        LoopChanged();
    }

    /// <summary>Forgets the loop without a message: the media is changing or stopping.</summary>
    private void DropLoop() { if (_ab.Clear()) LoopChanged(); }

    private void LoopUserSeek(long target)
    {
        if (!_ab.OnUserSeek(target)) return;
        Status = "Loop cleared (seeked outside A-B)";
        LoopChanged();
    }

    private void RunLoop()
    {
        if (_ab.A == null) return;
        if (!CanSeek) { DropLoop(); Status = "Loop cleared: this stream can't be seeked"; return; }
        long now = Environment.TickCount64;
        if (!_ab.Tick(_player.Time, _speed, _player.IsPlaying, now)) return;
        if (!_player.SeekToTime(_ab.A!.Value)) return;          // retried by AbRepeat if it never lands
        CancelResume();
        _naturalProgress = false; _lastUserSeekTick = now;      // looping is not proof of having watched to the end
        _seekTick = now;
        _tlPos = _ab.A.Value / (double)Math.Max(1, _player.Length);
        OnPropertyChanged(nameof(TimelinePosition));
    }

    /// <summary>The media ended while looping (a late tick). Replay it from A instead of moving down the playlist.</summary>
    private bool LoopHandlesEnd()
    {
        if (!_ab.Active) return false;
        if (StreamLoaded || _playingPath is not { } path) { DropLoop(); Status = "Loop ended: the stream finished"; return true; }
        _startTick = Environment.TickCount64;
        _pendingSeekMs = _ab.A; _seekTries = 0;
        _player.Play(path);
        _apply = true;
        return true;
    }

    private void LoopChanged()
    {
        OnPropertyChanged(nameof(LoopStartMs));
        OnPropertyChanged(nameof(LoopEndMs));
        OnPropertyChanged(nameof(LoopText));
        OnPropertyChanged(nameof(LoopStatus));
    }
}
