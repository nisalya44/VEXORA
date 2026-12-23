using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace Vexora.App;

/// <summary>The mini player's buttons. They sit in the video overlay and use the main view model, so there is no second set of playback logic.</summary>
public partial class MiniControls : UserControl
{
    private readonly MainViewModel _vm;
    public event Action? ReturnRequested, FullscreenRequested;

    public MiniControls(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Seek.SeekRequested += f => _vm.SeekFraction(f);
    }

    public void Refresh(bool playing, bool muted)
    {
        var icon = (Geometry)FindResource(playing ? "IcoPause" : "IcoPlay");
        if (!ReferenceEquals(PlayIcon.Data, icon)) PlayIcon.Data = icon;
        MuteIcon.Text = muted ? "\uE74F" : "\uE767";
    }

    private void Swallow(object s, MouseButtonEventArgs e) => e.Handled = true;       // a click on the bar is not a click on the video
    private void ToggleClock(object s, MouseButtonEventArgs e) => _vm.ToggleClock();
    private void Return(object s, RoutedEventArgs e) => ReturnRequested?.Invoke();
    private void Fullscreen(object s, RoutedEventArgs e) => FullscreenRequested?.Invoke();
}
