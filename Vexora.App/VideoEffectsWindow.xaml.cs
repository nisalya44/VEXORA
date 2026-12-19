using System.Windows;
using System.Windows.Media.Animation;
namespace Vexora.App;

public partial class VideoEffectsWindow : Window
{
    public VideoEffectsWindow(VideoManager manager, bool animate)
    {
        InitializeComponent();
        DataContext = manager;
        // A short fade of the content (the Window itself cannot fade without AllowsTransparency). Honours Preferences > Smooth transitions.
        if (animate)
            Loaded += (_, _) => Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
    }
}
