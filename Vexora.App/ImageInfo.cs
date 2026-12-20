using System.IO;
using System.Windows.Media.Imaging;
namespace Vexora.App;

/// <summary>Reads the real pixel size of an image file with the built-in WPF decoders. Never keeps the file open and never decodes the pixels.</summary>
public static class ImageInfo
{
    public static (int Width, int Height)? ReadSize(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) return null;
            var f = decoder.Frames[0];
            return f.PixelWidth > 0 && f.PixelHeight > 0 ? (f.PixelWidth, f.PixelHeight) : null;
        }
        catch { return null; }
    }

    /// <summary>Longest side the viewer will decode. Larger pictures are decoded down to this so a huge image can't exhaust memory.</summary>
    public const int MaxViewSide = 8192;

    /// <summary>
    /// Decodes a picture into a frozen bitmap that can be handed to the UI thread. <paramref name="maxSide"/> limits the longest side
    /// (0 = <see cref="MaxViewSide"/>). The file is opened with sharing and closed again, so it is never left locked. Null when unreadable.
    /// Call from a background thread.
    /// </summary>
    public static BitmapSource? Load(string path, int maxSide = 0)
    {
        try
        {
            int limit = maxSide > 0 ? maxSide : MaxViewSide;
            var size = ReadSize(path);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (size is { } sz && Math.Max(sz.Width, sz.Height) > limit)
            {
                if (sz.Width >= sz.Height) bmp.DecodePixelWidth = limit; else bmp.DecodePixelHeight = limit;
            }
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
