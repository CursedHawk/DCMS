using System.Text;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Media;
using NetVips;

namespace Dcms.UnitTests.Media;

public class MediaProcessingTests
{
    private static Image Rgb(int width, int height) =>
        (Image.Black(width, height) + new[] { 10, 120, 220 }).Cast(Enums.BandFormat.Uchar);

    private static byte[] CreatePng(int width, int height)
    {
        using var image = Rgb(width, height);
        return image.PngsaveBuffer();
    }

    /// <summary>A JPEG as a phone writes one: EXIF with an orientation (6 = turn 90° clockwise) and an owner.</summary>
    private static byte[] CreateRotatedJpeg(int width, int height)
    {
        using var image = Rgb(width, height).Mutate(m =>
        {
            m.Set(GValue.GIntType, "orientation", 6);
            m.Set(GValue.GStrType, "exif-ifd0-Copyright", "secret");
        });
        return image.JpegsaveBuffer(keep: Enums.ForeignKeep.All);
    }

    /// <summary>
    /// Two different frames stacked: libvips' animation layout, one page-height per frame. (Two
    /// identical frames would be saved as one.)
    /// </summary>
    private static byte[] CreateAnimatedGif(int width, int frameHeight)
    {
        using var first = Rgb(width, frameHeight);
        using var second = first.Invert();
        using var image = first.Join(second, Enums.Direction.Vertical).Mutate(m =>
        {
            m.Set(GValue.GIntType, "page-height", frameHeight);
            m.Set(GValue.ArrayIntType, "delay", new[] { 100, 100 });
        });
        return image.GifsaveBuffer();
    }

    private static int Pages(byte[] data)
    {
        using var image = Image.NewFromBuffer(data, "n=-1");
        return image.Height / image.PageHeight;
    }

    [Fact]
    public void Sanitizer_keeps_a_png_as_it_is_and_reports_its_size()
    {
        var result = new MediaSanitizer().SanitizeImage(CreatePng(120, 90));

        result.Width.Should().Be(120);
        result.Height.Should().Be(90);
        result.ContentType.Should().Be("image/png");
    }

    [Fact]
    public void Sanitizer_applies_the_orientation_then_strips_the_metadata()
    {
        var input = CreateRotatedJpeg(120, 90);
        using (var original = Image.NewFromBuffer(input))
        {
            original.GetFields().Should().Contain("exif-data", "the test needs metadata to strip");
        }

        var result = new MediaSanitizer().SanitizeImage(input);

        result.ContentType.Should().Be("image/jpeg");
        (result.Width, result.Height).Should().Be((90, 120), "the photo is turned upright before its orientation goes");
        using var reloaded = Image.NewFromBuffer(result.Data);
        reloaded.GetFields().Should().NotContain(f => f.StartsWith("exif", StringComparison.Ordinal));
    }

    [Fact]
    public void Sanitizer_keeps_an_animated_gif_animated()
    {
        var result = new MediaSanitizer().SanitizeImage(CreateAnimatedGif(40, 30));

        result.ContentType.Should().Be("image/gif");
        (result.Width, result.Height).Should().Be((40, 30), "the size is one frame's");
        Pages(result.Data).Should().Be(2);
    }

    [Fact]
    public void Sanitizer_rejects_images_over_the_dimension_limit()
    {
        var input = CreatePng(300, 300);
        var sanitizer = new MediaSanitizer { MaxDimension = 100 };

        var act = () => sanitizer.SanitizeImage(input);
        act.Should().Throw<MediaSanitizationException>();
    }

    [Fact]
    public void Sanitizer_and_ladder_refuse_an_animation_with_too_many_frames()
    {
        // Alternating frames, so the GIF saver cannot merge them into one.
        using var a = Rgb(2, 2);
        using var b = a.Invert();
        // One over VipsImages.MaxFrames (1000).
        var frames = Enumerable.Range(0, 1001).Select(i => i % 2 == 0 ? a : b).ToArray();
        using var strip = Image.Arrayjoin(frames, across: 1).Mutate(m =>
        {
            m.Set(GValue.GIntType, "page-height", 2);
            m.Set(GValue.ArrayIntType, "delay", Enumerable.Repeat(10, frames.Length).ToArray());
        });
        var gif = strip.GifsaveBuffer();

        new Action(() => new MediaSanitizer().SanitizeImage(gif))
            .Should().Throw<MediaSanitizationException>().WithMessage("*1001 frame(s)*");
        new Action(() => new WebpLadderGenerator().Generate(gif))
            .Should().Throw<MediaSanitizationException>().WithMessage("*1001 frame(s)*");
    }

    [Fact]
    public void Sanitizer_rejects_non_image_bytes()
    {
        var act = () => new MediaSanitizer().SanitizeImage("not an image"u8.ToArray());
        act.Should().Throw<MediaSanitizationException>();
    }

    [Fact]
    public void Sanitizer_refuses_formats_uploads_are_never_sniffed_to()
    {
        // libvips reads TIFF; this platform does not let it.
        using var image = Rgb(20, 20);
        var act = () => new MediaSanitizer().SanitizeImage(image.TiffsaveBuffer());
        act.Should().Throw<MediaSanitizationException>().WithMessage("*not a JPEG, PNG, GIF or WebP*");
    }

    [Fact]
    public void Sanitizer_rejects_a_truncated_image()
    {
        var png = CreatePng(200, 200);
        var act = () => new MediaSanitizer().SanitizeImage(png[..(png.Length / 2)]);
        act.Should().Throw<MediaSanitizationException>();
    }

    [Fact]
    public void Webp_ladder_produces_renditions_up_to_source_width_plus_thumb()
    {
        var input = CreatePng(1000, 800);

        var variants = new WebpLadderGenerator().Generate(input);

        var kinds = variants.Select(v => v.Kind).ToList();
        kinds.Should().Contain(["webp-320", "webp-640", "thumb"]);
        kinds.Should().NotContain(["webp-1280", "webp-1920"]); // wider than the 1000px source
        variants.Should().AllSatisfy(v =>
        {
            v.ContentType.Should().Be("image/webp");
            v.Data.Should().NotBeEmpty();
            v.Width.Should().BeLessThanOrEqualTo(1000);
        });
        variants.Single(v => v.Kind == "webp-640").Should().Match<GeneratedVariant>(v => v.Width == 640 && v.Height == 512);
        variants.Single(v => v.Kind == "thumb").Width.Should().Be(160);
    }

    [Fact]
    public void Webp_ladder_encodes_lossy()
    {
        // ImageSharp, left to its default, once encoded a PNG source LOSSLESS: Quality ignored,
        // near-PNG-sized renditions, most of media-worker's CPU. A lossy WebP holds a "VP8 " chunk;
        // a lossless one "VP8L".
        var variants = new WebpLadderGenerator().Generate(CreatePng(700, 500));

        variants.Should().AllSatisfy(v =>
        {
            var text = Encoding.ASCII.GetString(v.Data);
            text.Should().Contain("VP8 ").And.NotContain("VP8L");
        });
    }

    [Fact]
    public void Webp_ladder_keeps_an_animation_animated()
    {
        var variants = new WebpLadderGenerator().Generate(CreateAnimatedGif(400, 300));

        variants.Select(v => v.Kind).Should().Equal("webp-320", "thumb");
        variants.Should().AllSatisfy(v => Pages(v.Data).Should().Be(2));
        variants[0].Should().Match<GeneratedVariant>(v => v.Width == 320 && v.Height == 240);
    }

    [Theory]
    [InlineData(MediaCategory.Image, "image/png")]
    public void Sniffer_detects_png(MediaCategory expectedCategory, string expectedType)
    {
        var png = CreatePng(10, 10);

        var result = ContentSniffer.Sniff(png);

        result.Should().NotBeNull();
        result!.Category.Should().Be(expectedCategory);
        result.ContentType.Should().Be(expectedType);
    }

    [Fact]
    public void Sniffer_returns_null_for_unknown_bytes()
        => ContentSniffer.Sniff([0x00, 0x01, 0x02, 0x03]).Should().BeNull();

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><rect/></svg>")]
    [InlineData("<?xml version=\"1.0\"?>\n<!-- a logo -->\n<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>")]
    [InlineData("﻿<svg xmlns=\"http://www.w3.org/2000/svg\"/>")]
    public void Sniffer_detects_svg(string markup)
    {
        var result = ContentSniffer.Sniff(Encoding.UTF8.GetBytes(markup));

        result.Should().NotBeNull();
        result!.Category.Should().Be(MediaCategory.Image);
        result.ContentType.Should().Be("image/svg+xml");
    }

    [Fact]
    public void Sniffer_does_not_treat_html_with_inline_svg_as_svg()
    {
        var html = "<!DOCTYPE html><html><body><svg></svg></body></html>"u8.ToArray();

        ContentSniffer.Sniff(html).Should().BeNull();
    }

    [Fact]
    public void SvgSanitizer_strips_scripts_handlers_and_javascript_uris_but_keeps_geometry()
    {
        var dirty = """
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="24" height="24">
              <script>alert(1)</script>
              <rect width="24" height="24" onload="steal()" fill="#1d4ed8"/>
              <a xlink:href="javascript:alert(2)"><circle cx="12" cy="12" r="6"/></a>
            </svg>
            """u8.ToArray();

        var clean = Encoding.UTF8.GetString(SvgSanitizer.Sanitize(dirty));

        clean.Should().NotContain("<script");
        clean.Should().NotContain("onload");
        clean.Should().NotContain("javascript:");
        // Legitimate drawing survives.
        clean.Should().Contain("<rect");
        clean.Should().Contain("#1d4ed8");
        clean.Should().Contain("<circle");
    }

    [Fact]
    public void SvgSanitizer_tolerates_a_doctype_without_resolving_entities()
    {
        var withDoctype = """
            <?xml version="1.0"?>
            <!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd">
            <svg xmlns="http://www.w3.org/2000/svg"><rect width="4" height="4"/></svg>
            """u8.ToArray();

        var act = () => SvgSanitizer.Sanitize(withDoctype);

        act.Should().NotThrow();
    }

    [Fact]
    public void SvgSanitizer_rejects_non_svg_input()
    {
        var act = () => SvgSanitizer.Sanitize("not xml at all"u8.ToArray());

        act.Should().Throw<MediaSanitizationException>();
    }
}
