# ADR 0039: libvips (NetVips) for raster images, replacing ImageSharp

**Status:** accepted (2026-12-02) · supersedes [ADR 0001](0001-imagesharp-pinned-to-3x.md)

## Context

ADR 0001 pinned SixLabors.ImageSharp to 3.1.12 because every later release enforces a paid licence
key at build time. By December 2026 that version carried twelve advisories (seven High: TIFF
encoders writing past their buffers, ICC and BigTIFF allocation and loop bugs, HistogramEqualization)
whose only fixes are 3.2.0 and 4.1.2 — both behind the key. Dependency-Track reported them in the
source project and in every image that ships the media code.

## Decision

Raster images go through **libvips** by way of **NetVips** (MIT binding). The native packages —
libvips and the codecs built into it — are LGPL-3.0-or-later and loaded as a shared library, which
the LGPL allows; Dependency-Track files them under Weak Copyleft, outside the forbidden groups. Only the two Linux native packages are referenced — `NetVips.Native.linux-x64`
for development and tests, `NetVips.Native.linux-musl-x64` for the Alpine images.

- **Four loaders, by name.** Uploads are sniffed to JPEG, PNG, GIF or WebP; `VipsImages` refuses any
  buffer libvips would read with another loader (TIFF, SVG, PDF, HEIF…) and calls the allowed loader
  by its operation name, so nothing else in libvips sees tenant bytes.
- **Sanitising** keeps the format, applies the EXIF orientation, then drops EXIF/IPTC/XMP; the ICC
  profile stays (colour, not a payload). `fail_on=error`: a truncated file is refused, not half-read.
- **Animations stay animated**: GIF and WebP load every frame, and the webp ladder of an animated
  source is animated. SkiaSharp was the other candidate and was turned down for exactly this — it
  has no GIF encoder.
- The ladder uses `thumbnail_buffer`, which shrinks while decoding.

## Consequences

- No licence key, no build-time check; the advisories leave with the package.
- Behaviour changes: phone photos are now stored upright (ImageSharp dropped the orientation without
  applying it), and JPEG/WebP re-encode at quality 90.
- ~15 MB of native libraries in admin-api, jobs-worker and media-worker. NetVips.Native is scanned as
  one NuGet component; libvips advisories reach Dependency-Track under that name.
