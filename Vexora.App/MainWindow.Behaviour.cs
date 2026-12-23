using System.IO;
using System.Windows;
namespace Vexora.App;

// VLC-style interface behaviour: pause when minimized, open videos in full screen.
public partial class MainWindow
{
    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".opus", ".wma", ".ogg" };
    private bool _pausedByMinimize;

    private void StartVlcStyleBehaviour()
    {
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                if (!_settings.Current.Playback.Engine.PauseWhenMinimized || !_player.IsPlaying) return;
                _vm.PlayPauseCommand.Execute(null);
                _pausedByMinimize = true;
            }
            else if (_pausedByMinimize)
            {
                _pausedByMinimize = false;
                if (!_player.IsPlaying) _vm.PlayPauseCommand.Execute(null);
            }
        };
        _vm.PlayingChanged += path => Dispatcher.BeginInvoke(new Action(() =>
        {
            var engine = _settings.Current.Playback.Engine;
            if (path.Length == 0 || !engine.StartVideoFullscreen || !engine.EnableVideo) return;
            if (WindowStyle != WindowStyle.None && !AudioTypes.Contains(Path.GetExtension(path))) ToggleFullscreen();
        }));
    }
}
