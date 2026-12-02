using NetVips;

namespace Dcms.Shared.Media;

public sealed record GeneratedVariant(string Kind, byte[] Data, string ContentType, int Width, int Height);

/// <summary>
/// Produces the webp responsive ladder for an image: widths 320/640/1280/1920
/// (skipping any wider than the source) plus a 160px square-ish thumbnail. All
/// outputs are webp; an animated source gives animated renditions.
/// </summary>
public sealed class WebpLadderGenerator
{
    private static readonly int[] Widths = [320, 640, 1280, 1920];
    private const int ThumbWidth = 160;

    public IReadOnlyList<GeneratedVariant> Generate(byte[] imageBytes)
    {
        var format = VipsImages.Detect(imageBytes)
            ?? throw new MediaSanitizationException("Unrecognized or corrupt image: not a JPEG, PNG, GIF or WebP.");
        int sourceWidth;
        using (var source = VipsImages.Load(imageBytes, format))
        {
            sourceWidth = source.Width;
        }

        var variants = new List<GeneratedVariant>();
        foreach (var width in Widths.Where(w => w <= sourceWidth))
        {
            variants.Add(Encode(imageBytes, format, $"webp-{width}", width));
        }

        // Always include at least one rendition (the original width) and a thumb.
        if (variants.Count == 0)
        {
            variants.Add(Encode(imageBytes, format, $"webp-{sourceWidth}", sourceWidth));
        }
        variants.Add(Encode(imageBytes, format, "thumb", Math.Min(ThumbWidth, sourceWidth)));

        return variants;
    }

    private static GeneratedVariant Encode(byte[] imageBytes, VipsFormat format, string kind, int targetWidth)
    {
        // thumbnail_buffer shrinks while it decodes (a JPEG at 1/8 scale is barely read), and the
        // height bound is only there to make the width the one that decides.
        using var resized = Image.ThumbnailBuffer(imageBytes, targetWidth, format.Animated ? "n=-1" : "",
            height: 10_000_000, size: Enums.Size.Down, failOn: Enums.FailOn.Error);
        var data = resized.WebpsaveBuffer(q: 80, keep: Enums.ForeignKeep.None);
        return new GeneratedVariant(kind, data, "image/webp", resized.Width, resized.PageHeight);
    }
}
