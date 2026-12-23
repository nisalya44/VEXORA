using System.IO;
using System.Windows;
namespace Vexora.App;

// VLC-style interface behaviour: pause when minimized, open videos in full screen.
public partial class MainWindow
{
    private static readonly HashSet<string> AudioTypes = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".opus", ".wma", ".ogg" };

    private void StartVlcStyleBehaviour()
    {
        StateChanged += (_, _) => ApplyMinimizeRule();      // Phase 7I: a visible mini player keeps playback going
        _vm.PlayingChanged += path => Dispatcher.BeginInvoke(new Action(() =>
        {
            var engine = _settings.Current.Playback.Engine;
            if (_miniActive || path.Length == 0 || !engine.StartVideoFullscreen || !engine.EnableVideo) return;
            if (WindowStyle != WindowStyle.None && !AudioTypes.Contains(Path.GetExtension(path))) ToggleFullscreen();
        }));
    }
}
