using Vexora.Infrastructure;
namespace Vexora.App;

public partial class MainWindow
{
    private SubtitleSearchWindow? _findSubsWin;

    private void FindSubtitles(string video)
    {
        if (!HasVideoOutput()) { _vm.Status = "No subtitle tracks"; return; }     // audio files have nothing to match
        if (_findSubsWin != null) { _findSubsWin.Activate(); return; }
        var window = _findSubsWin = new SubtitleSearchWindow(video, _player, _av, new SubtitleKeyStore(_settings.DataDirectory), () => _vm.PlayingPath) { Owner = this };
        Action<string> close = path => { if (!string.Equals(path, video, StringComparison.OrdinalIgnoreCase)) window.Close(); };
        _vm.PlayingChanged += close;
        window.Closed += (_, _) => { _vm.PlayingChanged -= close; _findSubsWin = null; };
        window.Show();
    }
}
