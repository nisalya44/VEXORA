using System.IO;
using System.Windows;
using System.Windows.Threading;
namespace Vexora.App;

public partial class MainWindow
{
    private readonly List<string> _shellFiles = new();
    private readonly DispatcherTimer _shellTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _playlistReady;

    /// <summary>Plays files opened from Explorer ("Open", "Open with", or files dropped on the exe).</summary>
    public void OpenFromShell(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (_shellFiles.Count == 0)
        {
            if (_miniActive) _mini?.Activate();
            else
            {
                if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
                Activate();
            }
        }
        _shellFiles.AddRange(paths);
        _shellTimer.Stop(); _shellTimer.Start();      // Explorer sends a multi-selection one file at a time
    }

    private void StartShellOpen() => _shellTimer.Tick += (_, _) =>
    {
        if (!_playlistReady) return;                  // loading the saved playlist would replace what we add
        _shellTimer.Stop();
        var paths = _shellFiles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        _shellFiles.Clear();
        try { _vm.Add(paths.Where(File.Exists).Concat(paths.Where(Directory.Exists).SelectMany(Scan)).ToList()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _vm.Status = "Couldn't open that folder"; }
        Overlay.Focus();
    };
}
