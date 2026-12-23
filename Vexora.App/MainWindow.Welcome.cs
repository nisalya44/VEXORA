using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
namespace Vexora.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _welcomeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _idleTicks = 1;

    // Shows the welcome screen whenever nothing is open, even if the playlist still has entries.
    private void WatchWelcome()
    {
        _welcomeTimer.Tick += (_, _) => UpdateWelcome();
        _welcomeTimer.Start();
        UpdateWelcome();
    }

    private void UpdateWelcome()
    {
        bool idle = _player.Native.State is VLCState.NothingSpecial or VLCState.Stopped or VLCState.Ended or VLCState.Error;
        _idleTicks = idle ? Math.Min(_idleTicks + 1, 2) : 0;    // two ticks, so it never flashes between tracks
        Welcome.Visibility = _idleTicks >= 2 ? Visibility.Visible : Visibility.Collapsed;
    }
}
