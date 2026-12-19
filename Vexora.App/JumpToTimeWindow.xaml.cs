using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vexora.Core;
namespace Vexora.App;

/// <summary>Type a time, see exactly where it will go, press Enter. Invalid or out-of-range times cannot be submitted.</summary>
public partial class JumpToTimeWindow : Window
{
    private readonly long _duration;
    public long ResultMs { get; private set; }

    public JumpToTimeWindow(long durationMs, long currentMs)
    {
        InitializeComponent();
        _duration = durationMs;
        Info.Text = durationMs > 0 ? $"Media length {TimeFormat.Format(durationMs)}. Playback continues from the new position." : "Start playing a video first.";
        Input.Text = TimeFormat.Format(Math.Min(currentMs, Math.Max(0, durationMs)));
        Loaded += (_, _) => { Input.Focus(); Input.SelectAll(); };
        Validate();
    }

    private void InputChanged(object s, TextChangedEventArgs e) { if (IsLoaded || Result != null) Validate(); }

    private bool Validate()
    {
        if (GoBtn == null || Result == null) return false;
        var ok = false;
        string text; Brush brush = (Brush)FindResource("Muted");
        if (_duration <= 0) text = "No media is loaded.";
        else if (!TimeFormat.TryParse(Input.Text, out long ms)) text = "Enter a time like 01:25:30, 12:45 or 90 (seconds).";
        else if (ms >= _duration) text = $"That is past the end. The media is {TimeFormat.Format(_duration)} long.";
        else
        {
            ok = true; ResultMs = ms;
            text = $"Will jump to {TimeFormat.Format(ms)}  of  {TimeFormat.Format(_duration)}";
            brush = (Brush)FindResource("AccentHi");
        }
        if (!ok && _duration > 0) brush = new SolidColorBrush(Color.FromRgb(0xE5, 0x53, 0x4B));
        Result.Text = text; Result.Foreground = brush;
        GoBtn.IsEnabled = ok;
        return ok;
    }

    private void Go(object s, RoutedEventArgs e) { if (Validate()) DialogResult = true; }
}
