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
}
