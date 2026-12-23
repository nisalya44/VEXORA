using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vexora.Infrastructure;
namespace Vexora.App;

// The picture above the timeline while the pointer is on it. Local video files only.
public partial class MainWindow
{
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private VlcFramePreview? _preview;
    private WriteableBitmap? _previewImage;
    private long _previewClosedAt;

    private void StartSeekPreview()
    {
        Timeline.PreviewWanted += ShowSeekPreview;
        Timeline.PreviewClosed += () => _previewClosedAt = Environment.TickCount64;
        _previewTimer.Tick += (_, _) => UpdateSeekPreview();
    }

    private void StopSeekPreview()
    {
        _previewTimer.Stop();
        _preview?.Dispose(); _preview = null;
    }

    private void ShowSeekPreview(long timeMs)
    {
        try
        {
            var path = _vm.PlayingPath;
            if (!_settings.Current.Playback.SeekPreview || LowEndOn || path == null || !File.Exists(path)
                || AudioStage.Visibility == System.Windows.Visibility.Visible || _player.Native.VideoTrackCount <= 0)
            {
                Timeline.HidePreview();
                return;
            }
            _preview ??= _player.CreateFramePreview();
            if (_preview.Path != path) _previewImage = null;
            _previewClosedAt = 0;
            _preview.Request(path, timeMs);
            Timeline.ShowPreview(_previewImage);
            _previewTimer.Start();
        }
        catch (Exception ex) { Timeline.HidePreview(); _vm.Status = "Preview not available: " + ex.Message; }
    }

    private void UpdateSeekPreview()
    {
        if (_preview == null) { _previewTimer.Stop(); return; }
        // Let the file go when the video changes, or a few seconds after the pointer leaves.
        if (_preview.Path != _vm.PlayingPath || (_previewClosedAt != 0 && Environment.TickCount64 - _previewClosedAt > 5000))
        {
            _preview.Stop(); _previewImage = null; _previewTimer.Stop();
            return;
        }
        _preview.Tick();
        if (!_preview.TryTakeFrame(out var pixels, out var w, out var h)) return;
        bool resized = _previewImage == null || _previewImage.PixelWidth != w || _previewImage.PixelHeight != h;
        if (resized) _previewImage = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        _previewImage!.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        if (resized && _previewClosedAt == 0) Timeline.ShowPreview(_previewImage);
    }
}
