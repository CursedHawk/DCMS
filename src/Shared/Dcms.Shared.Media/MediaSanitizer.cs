using NetVips;

namespace Dcms.Shared.Media;

public sealed record SanitizedImage(byte[] Data, string ContentType, int Width, int Height);

public sealed class MediaSanitizationException(string message) : Exception(message);

/// <summary>
/// Re-encodes raster images through libvips to neutralize embedded payloads and strip metadata
/// (EXIF/IPTC/XMP), enforcing dimension limits. SVG is vector XML with a different threat model
/// and is handled by <see cref="SvgSanitizer"/>; other non-raster image types have no safe
/// re-encode here and are rejected.
/// </summary>
public sealed class MediaSanitizer
{
    public int MaxDimension { get; init; } = 8000;

    public SanitizedImage SanitizeImage(byte[] input)
    {
        var format = VipsImages.Detect(input)
            ?? throw new MediaSanitizationException("Unrecognized or corrupt image: not a JPEG, PNG, GIF or WebP.");

        try
        {
            using var loaded = VipsImages.Load(input, format);
            // Read from the header: nothing is decoded until the size is known to be allowed.
            if (loaded.Width > MaxDimension || loaded.PageHeight > MaxDimension)
            {
                throw new MediaSanitizationException(
                    $"Image exceeds the maximum dimension of {MaxDimension}px ({loaded.Width}x{loaded.PageHeight}).");
            }

            // The EXIF orientation goes with the rest of the metadata, so apply it first: a phone
            // photo would otherwise come out on its side.
            using var image = loaded.Autorot();
            // ICC is kept: it is colour, not a payload, and without it a wide-gamut photo shifts.
            var data = format.ContentType switch
            {
                "image/jpeg" => image.JpegsaveBuffer(q: 90, keep: Enums.ForeignKeep.Icc),
                "image/png" => image.PngsaveBuffer(keep: Enums.ForeignKeep.Icc),
                "image/gif" => image.GifsaveBuffer(keep: Enums.ForeignKeep.None),
                _ => image.WebpsaveBuffer(q: 90, keep: Enums.ForeignKeep.Icc),
            };
            return new SanitizedImage(data, format.ContentType, image.Width, image.PageHeight);
        }
        catch (VipsException ex)
        {
            throw new MediaSanitizationException("Unrecognized or corrupt image: " + ex.Message.Trim());
        }
    }
}
