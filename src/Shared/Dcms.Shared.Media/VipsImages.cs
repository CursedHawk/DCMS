using NetVips;

namespace Dcms.Shared.Media;

/// <summary>A raster format uploads may be, and the one libvips loader allowed to read it.</summary>
internal sealed record VipsFormat(string ContentType, string Loader, bool Animated);

/// <summary>
/// Loads untrusted image bytes through libvips (NetVips), with only the four loaders uploads are
/// sniffed to. libvips picks a loader from the bytes and ships many more — TIFF, SVG, PDF, HEIF —
/// each attack surface this platform has no use for, so a buffer none of the four claims is refused
/// and the chosen loader is called by name rather than left to a second detection.
/// </summary>
internal static class VipsImages
{
    // Keyed by the class FindLoadBuffer names (a build may read PNG through libspng or libpng, GIF
    // through libnsgif); called by the operation that class implements.
    private static readonly Dictionary<string, VipsFormat> Formats = new(StringComparer.Ordinal)
    {
        ["VipsForeignLoadJpegBuffer"] = new("image/jpeg", "jpegload_buffer", Animated: false),
        ["VipsForeignLoadPngBuffer"] = new("image/png", "pngload_buffer", Animated: false),
        ["VipsForeignLoadSpngBuffer"] = new("image/png", "pngload_buffer", Animated: false),
        ["VipsForeignLoadNsgifBuffer"] = new("image/gif", "gifload_buffer", Animated: true),
        ["VipsForeignLoadGifBuffer"] = new("image/gif", "gifload_buffer", Animated: true),
        ["VipsForeignLoadWebpBuffer"] = new("image/webp", "webpload_buffer", Animated: true),
    };

    static VipsImages()
    {
        // The operation cache keeps recent results for re-use; each image here is touched once,
        // so it would only hold decoded pixels in a worker that processes thousands.
        Cache.Max = 0;
    }

    public static VipsFormat? Detect(byte[] data)
    {
        try
        {
            return Image.FindLoadBuffer(data) is { } loader ? Formats.GetValueOrDefault(loader) : null;
        }
        catch (VipsException)
        {
            return null;
        }
    }

    /// <summary>Every frame of an animation, so a GIF or WebP stays animated. Pixels decode lazily.</summary>
    public static Image Load(byte[] data, VipsFormat format)
    {
        var options = new VOption { { "fail_on", Enums.FailOn.Error } };
        if (format.Animated)
        {
            options.Add("n", -1);
        }
        return (Image)Operation.Call(format.Loader, options, data);
    }
}
