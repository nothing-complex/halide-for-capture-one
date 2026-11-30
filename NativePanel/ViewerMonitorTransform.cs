using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Capture One draws device RGB into this layer. The worker, histogram, pixel
// inspector and preview PNG all use sRGB. Convert only the image being painted.
internal sealed class ViewerMonitorTransform
{
    private static readonly ColorContext Srgb = new(PixelFormats.Bgra32);
    private string? profilePath;
    private ColorContext? destination;
    private BitmapSource? source;
    private BitmapSource? result;

    internal BitmapSource Apply(BitmapSource bitmap, string? path)
    {
        if (!string.Equals(profilePath, path, StringComparison.OrdinalIgnoreCase))
        {
            source = result = null;
            ColorContext? next = null;
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
            {
                var profile = new ColorContext(new Uri(path));
                if (!profile.Equals(Srgb)) next = profile;
            }
            destination = next;
            profilePath = path;
        }
        if (destination is null) return bitmap;
        if (ReferenceEquals(source, bitmap) && result is not null) return result;
        var deviceRgb = new ColorConvertedBitmap(bitmap, Srgb, destination, PixelFormats.Bgra32);
        deviceRgb.Freeze();
        source = bitmap;
        return result = deviceRgb;
    }
}
