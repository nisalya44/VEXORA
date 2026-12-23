using System.Windows;
using System.Windows.Controls;
using Vexora.Core;
namespace Vexora.App;

public partial class AudioMixerWindow : Window
{
    private static readonly string[] ModeNames = { "Original (automatic)", "Stereo", "Reverse Stereo", "Left Channel", "Right Channel", "Dolby Surround" };
    private static readonly string[] SpeakerNames = { "Front Left", "Centre", "Front Right", "Rear Left", "Rear Centre", "Rear Right", "Side Left", "Side Right", "LFE" };
    private readonly AvManager _av;
    private readonly ComboBox[] _rows = new ComboBox[AudioMixerSettings.SpeakerCount];
    private bool _loading = true;

    public AudioMixerWindow(AvManager manager)
    {
        InitializeComponent();
        _av = manager;
        Mode.ItemsSource = ModeNames;
        for (int i = 0; i < _rows.Length; i++)
        {
            var input = (Speaker)i;
            var box = _rows[i] = new ComboBox { ItemsSource = SpeakerNames, Width = 180, Height = 28 };
            box.SelectionChanged += (_, _) =>
            {
                if (_loading || box.SelectedIndex < 0) return;
                _av.SaveRouting(input, (Speaker)box.SelectedIndex);
                ShowRestartNote();
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = SpeakerNames[i] + "  \u2192", Width = 130, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(box);
            Rows.Children.Add(row);
        }
        Refresh();
    }

    public void Refresh()
    {
        _loading = true;
        Mode.SelectedIndex = (int)_av.ChannelMode;
        for (int i = 0; i < _rows.Length; i++) _rows[i].SelectedIndex = _av.Mixer.Routing[i];
        Normalize.IsChecked = _av.Mixer.Normalize;
        RoutingPanel.IsEnabled = _av.RoutingAvailable;
        Unavailable.Visibility = _av.RoutingAvailable ? Visibility.Collapsed : Visibility.Visible;
        _loading = false;
        ShowRestartNote();
    }

    private void ShowRestartNote() => RestartNote.Visibility = _av.RoutingNeedsRestart ? Visibility.Visible : Visibility.Hidden;

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && Mode.SelectedIndex >= 0) _av.SelectChannelMode((ChannelMode)Mode.SelectedIndex);
    }
    private void NormalizeClicked(object sender, RoutedEventArgs e) { _av.SaveRoutingNormalize(Normalize.IsChecked == true); ShowRestartNote(); }
    private void Reset(object sender, RoutedEventArgs e) { _av.ResetMixer(); Refresh(); }
}
