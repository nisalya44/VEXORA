using LibVLCSharp.Shared;
using Vexora.Core;
namespace Vexora.Infrastructure;

/// <summary>
/// Video effects on top of a LibVLC <see cref="MediaPlayer"/>: the "adjust" filter (SetAdjustInt / SetAdjustFloat with
/// <see cref="VideoAdjustOption"/>), Scale, AspectRatio, CropGeometry and SetDeinterlace.
/// All of these change the live video output; none of them restarts playback or touches the media file.
/// Every call is wrapped so a disposed player, missing media or an unsupported output can never throw into the UI.
/// </summary>
public sealed class VlcVideoEffects : IVideoEffects
{
    private readonly MediaPlayer _mp;
    public VlcVideoEffects(MediaPlayer mediaPlayer) => _mp = mediaPlayer;

    public bool HasVideo
    {
        get
        {
            try { return _mp.VoutCount > 0 || _mp.VideoTrackCount > 0; }
            catch { return false; }
        }
    }

    public bool ApplyPicture(bool enabled, PictureValues values)
    {
        try
        {
            if (!enabled)
            {
                _mp.SetAdjustInt(VideoAdjustOption.Enable, 0);       // stops the adjust filter; the video returns to its native picture
                return _mp.AdjustInt(VideoAdjustOption.Enable) == 0;
            }
            var v = values.Clamped();
            _mp.SetAdjustInt(VideoAdjustOption.Enable, 1);           // the filter must be running before the values are honoured
            _mp.SetAdjustFloat(VideoAdjustOption.Brightness, v.Brightness);
            _mp.SetAdjustFloat(VideoAdjustOption.Contrast, v.Contrast);
            _mp.SetAdjustFloat(VideoAdjustOption.Saturation, v.Saturation);
            _mp.SetAdjustFloat(VideoAdjustOption.Gamma, v.Gamma);
            // LibVLC ignores a call whose type does not match the option, so hue is tried as an integer first and as a float only if the read-back differs.
            _mp.SetAdjustInt(VideoAdjustOption.Hue, v.Hue);
            if (_mp.AdjustInt(VideoAdjustOption.Hue) != v.Hue) _mp.SetAdjustFloat(VideoAdjustOption.Hue, v.Hue);
            return _mp.AdjustInt(VideoAdjustOption.Enable) == 1
                && Math.Abs(_mp.AdjustFloat(VideoAdjustOption.Brightness) - v.Brightness) < 0.02f
                && Math.Abs(_mp.AdjustFloat(VideoAdjustOption.Contrast) - v.Contrast) < 0.02f;
        }
        catch { return false; }
    }

    public bool SetScale(float scale)
    {
        try
        {
            _mp.Scale = Math.Max(0f, scale);                          // 0 = fit to the window
            return Math.Abs(_mp.Scale - Math.Max(0f, scale)) < 0.01f; // reads the setting back; a vout that cannot scale may still ignore it visually
        }
        catch { return false; }
    }

    public bool SetAspectRatio(string? ratio)
    {
        try
        {
            _mp.AspectRatio = string.IsNullOrEmpty(ratio) ? null : ratio;   // null restores the media's own ratio; LibVLC ignores invalid ones
            return string.IsNullOrEmpty(ratio) || string.Equals(_mp.AspectRatio, ratio, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    public bool SetCrop(string? geometry)
    {
        try
        {
            _mp.CropGeometry = geometry ?? "";                         // "" unsets the crop filter
            return true;                                               // LibVLC 3 reports nothing back for crop; the vout parses the string when it applies it
        }
        catch { return false; }
    }

    public bool SetDeinterlace(string? mode)
    {
        try { _mp.SetDeinterlace(string.IsNullOrEmpty(mode) ? null : mode); return true; }   // null switches deinterlacing off
        catch { return false; }
    }

    public bool TryGetVideoSize(out int width, out int height)
    {
        width = height = 0;
        try
        {
            uint w = 0, h = 0;
            if (!_mp.Size(0, ref w, ref h) || w == 0 || h == 0) return false;
            width = (int)w; height = (int)h;
            return true;
        }
        catch { return false; }
    }
}
