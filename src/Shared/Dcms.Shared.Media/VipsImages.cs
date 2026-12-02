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

    // A frame is bounded by MediaSanitizer.MaxDimension; these bound the whole animation, which a
    // few MB of GIF can otherwise inflate to gigabytes of pixels (every frame is decoded).
    public const int MaxFrames = 1000;
    public const long MaxTotalPixels = 256_000_000;

    /// <summary>
    /// Every frame of an animation, so a GIF or WebP stays animated. Pixels decode lazily; the
    /// frame count and total size are checked from the header before anything is decoded.
    /// </summary>
    public static Image Load(byte[] data, VipsFormat format)
    {
        var options = new VOption { { "fail_on", Enums.FailOn.Error } };
        if (format.Animated)
        {
            options.Add("n", -1);
        }
        var image = (Image)Operation.Call(format.Loader, options, data);
        var frames = image.Height / Math.Max(1, image.PageHeight);
        if (frames > MaxFrames || (long)image.Width * image.Height > MaxTotalPixels)
        {
            var message = $"Image is too large to process: {frames} frame(s) of {image.Width}x{image.PageHeight} " +
                $"(at most {MaxFrames} frames and {MaxTotalPixels / 1_000_000} megapixels in all).";
            image.Dispose();
            throw new MediaSanitizationException(message);
        }
        return image;
    }
}
