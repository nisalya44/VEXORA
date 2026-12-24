using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Vexora.Core;
using Vexora.Infrastructure;
namespace Vexora.App;

// Phase 7D: shows the visualizer for audio-only local files and keeps the analysis player in step with the audible one.
// Network streams are left out on purpose: analysing them would open a second connection.
public partial class MainWindow
{
    private readonly DispatcherTimer _visTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private VlcAudioTap? _tap;
    private string? _audioPath;          // the file already recognised as audio-only
    private bool _metaDone;

    private void StartVisualizer()
    {
        _visTimer.Tick += (_, _) => UpdateVisualizer();
        _visTimer.Start();
        _vm.PlayingChanged += _ => { if (_vm.Selected != null) PlaylistList.ScrollIntoView(_vm.Selected); };
    }

    private void StopVisualizer()
    {
        _visTimer.Stop();
        Visualizer.Stop();
        _tap?.Dispose(); _tap = null;
    }

    private void UpdateVisualizer()
    {
        try
        {
            var path = _vm.PlayingPath;
            var state = _player.Native.State;
            bool loaded = path != null && state is VLCState.Playing or VLCState.Paused;
            if (path != _audioPath)
            {
                // Between two songs stay on the stage, so it does not flash; anything that is not audio-only hides it below.
                _audioPath = loaded && AudioMedia.IsAudioOnly(path!, _player.Native.VideoTrackCount, _player.Native.AudioTrackCount, _player.Time) ? path : null;
                _metaDone = false;
                if (_audioPath != null) { TrackTitle.Text = Path.GetFileNameWithoutExtension(path); TrackArtist.Text = ""; CoverImage.Source = null; CoverImage.Visibility = Visibility.Collapsed; }
            }
            bool waiting = path != null && AudioMedia.HasAudioExtension(path) && state is VLCState.Opening or VLCState.Buffering;
            if ((!loaded && !waiting) || (loaded && _audioPath == null))
            {
                AudioStage.Visibility = Visibility.Collapsed;
                Visualizer.Stop();
                _tap?.Stop();
                if (state is VLCState.Stopped or VLCState.Ended) _audioPath = null;
                return;
            }
            AudioStage.Visibility = Visibility.Visible;
            bool enabled = _settings.Current.Playback.VisualizerEnabled;
            var style = _settings.Current.Playback.VisualizerStyle;
            VisToggle.Content = enabled ? "Visualizer: On" : "Visualizer: Off";
            VisStyle.Content = style switch { VisualizerStyle.Circular => "Circular", VisualizerStyle.Waveform => "Waveform", _ => "Bars" };
            var playback = _settings.Current.Playback;
            VisNeon.Content = playback.VisualizerNeon ? "Neon: On" : "Neon: Off";
            VisColor.Content = "Colour: " + playback.VisualizerPalette;
            VisStyle.IsEnabled = VisNeon.IsEnabled = VisColor.IsEnabled = enabled;
            // The mini player is small and already shows the title, so the visualizer gets the whole area. With the
            // visualizer switched off the header stays, so it can be switched on again.
            AudioHeader.Visibility = _miniActive && enabled ? Visibility.Collapsed : Visibility.Visible;
            if (!enabled) { Visualizer.Stop(); _tap?.Stop(); }
            if (!loaded) return;
            if (!_metaDone && _player.Time > 300) ShowTrackInfo();
            if (!enabled) return;
            _tap ??= _player.CreateAudioTap();
            _tap.Follow(path!, _player.Time, state == VLCState.Paused, _player.Native.Rate, _player.AudioTrack);
            Visualizer.LowPower = LowEndOn;
            Visualizer.SetLook(playback.VisualizerNeon && !LowEndOn, playback.VisualizerPalette);
            Visualizer.Start(_tap, style, _player.AudioDelayMs, state == VLCState.Paused);
        }
        catch (Exception ex)
        {
            _visTimer.Stop(); Visualizer.Stop(); AudioStage.Visibility = Visibility.Collapsed;
            _vm.Status = "Visualizer turned off: " + ex.Message;
        }
    }

    private void ShowTrackInfo()
    {
        _metaDone = true;
        using var media = _player.Native.Media;
        if (media == null) return;
        if (media.Meta(MetadataType.Title) is { Length: > 0 } title) TrackTitle.Text = title;
        TrackArtist.Text = string.Join("  •  ", new[] { media.Meta(MetadataType.Artist), media.Meta(MetadataType.Album) }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (media.Meta(MetadataType.ArtworkURL) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile && File.Exists(uri.LocalPath))
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = 112; image.UriSource = uri; image.EndInit();
                CoverImage.Source = image; CoverImage.Visibility = Visibility.Visible;
            }
            catch { /* unreadable artwork is simply not shown */ }
        }
    }

    private void ToggleVisualizer(object s, RoutedEventArgs e)
    {
        _settings.Current.Playback.VisualizerEnabled = !_settings.Current.Playback.VisualizerEnabled;
        _settings.Save();
        UpdateVisualizer();
    }

    private void ToggleNeon(object s, RoutedEventArgs e)
    {
        _settings.Current.Playback.VisualizerNeon = !_settings.Current.Playback.VisualizerNeon;
        _settings.Save();
        UpdateVisualizer();
    }

    private void NextPalette(object s, RoutedEventArgs e)
    {
        var p = _settings.Current.Playback;
        p.VisualizerPalette = (VisualizerPalette)(((int)p.VisualizerPalette + 1) % Enum.GetValues<VisualizerPalette>().Length);
        _settings.Save();
        UpdateVisualizer();
    }

    private void NextVisualizerStyle(object s, RoutedEventArgs e)
    {
        _settings.Current.Playback.VisualizerStyle = (VisualizerStyle)(((int)_settings.Current.Playback.VisualizerStyle + 1) % 3);
        _settings.Save();
        UpdateVisualizer();
    }
}
