using SkiaSharp;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     Shrinks an image attachment of an LLM query to a long edge of <c>maxImageDimension</c> pixels before it is
///     sent: the vision models downscale a larger image anyway, so the extra pixels only cost request
///     size (an ingress in front of the provider may refuse the body) and nothing in quality. Steps: the header is
///     read first (dimensions and EXIF orientation, no pixels); an image whose long edge is within the limit is
///     returned as it is, byte for byte. A larger one is decoded (JPEG at the smallest IDCT scale that still covers
///     the target, so a 12 MP photo never needs 12 MP of memory), turned upright, resized with its aspect ratio
///     kept, drawn on white (a transparent PNG is flattened) and encoded as JPEG with the configured quality; the
///     encoder writes no metadata, so EXIF, GPS and ICC data are gone. Every Skia object lives inside a
///     <c>using</c> block of one call, so no native memory outlives it.
/// </summary>
internal static class LlmImageDownscaler
{
    /// <summary>
    ///     The most pixels a decoded image may have (after the JPEG IDCT scaling): 50 megapixels, 200 MB as RGBA.
    ///     A larger image is refused before its pixels are decoded; a 48 MP phone JPEG decodes at 1/2 or less.
    /// </summary>
    internal const long MaxDecodedPixels = 50_000_000;

    /// <summary>
    ///     The most pixels of an image the codec cannot decode at a reduced scale (PNG, WebP): 25 megapixels, 100 MB as
    ///     RGBA. Large screenshots fit; a larger one is refused before its pixels are decoded.
    /// </summary>
    internal const long MaxUnscaledDecodedPixels = 25_000_000;

    /// <summary>
    ///     One decode per process at a time, as for OCR: concurrent executions with large images would otherwise each
    ///     hold their decode buffer in native memory at once. A decode takes tens of milliseconds.
    /// </summary>
    private static readonly SemaphoreSlim DecodeGate = new(1, 1);

    /// <summary>What was sent for one image, for the log line and the limits.</summary>
    /// <param name="Bytes">The bytes to send (the input itself when <paramref name="Downscaled" /> is false).</param>
    /// <param name="MediaType">The media type of <paramref name="Bytes" />.</param>
    /// <param name="SourceWidth">Width of the input, upright (EXIF orientation applied).</param>
    /// <param name="SourceHeight">Height of the input, upright.</param>
    /// <param name="Width">Width of what is sent, upright.</param>
    /// <param name="Height">Height of what is sent, upright.</param>
    /// <param name="Downscaled">Whether the image was resized and re-encoded.</param>
    internal sealed record Result(
        byte[] Bytes,
        string MediaType,
        int SourceWidth,
        int SourceHeight,
        int Width,
        int Height,
        bool Downscaled);

    /// <summary>
    ///     The image to send for <paramref name="bytes" /> (a JPEG, PNG or WebP of <paramref name="mediaType" />):
    ///     unchanged when its upright long edge is at most <paramref name="maxDimension" />, else downscaled to it
    ///     and encoded as JPEG with <paramref name="jpegQuality" />. An image whose header cannot be read, that is
    ///     too large to decode or that fails to decode is an <see cref="InvalidOperationException" /> naming
    ///     <paramref name="path" />.
    /// </summary>
    public static Result Process(string path, byte[] bytes, string mediaType, int maxDimension, int jpegQuality)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDimension);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jpegQuality);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(jpegQuality, 100);

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidOperationException(
            $"Attachment '{path}' starts like {mediaType} but its image header could not be read. Nothing was sent.");

        var stored = codec.Info;
        var origin = codec.EncodedOrigin;
        var swapsAxes = SwapsAxes(origin);
        var sourceWidth = swapsAxes ? stored.Height : stored.Width;
        var sourceHeight = swapsAxes ? stored.Width : stored.Height;
        var longEdge = Math.Max(sourceWidth, sourceHeight);
        if (longEdge <= maxDimension)
        {
            return new Result(bytes, mediaType, sourceWidth, sourceHeight, sourceWidth, sourceHeight, false);
        }

        var (width, height) = TargetSize(sourceWidth, sourceHeight, maxDimension);

        // The decode size, stored orientation: the smallest IDCT scale (JPEG) that still covers the target size.
        var targetStoredLongEdge = swapsAxes ? Math.Max(height, width) : Math.Max(width, height);
        var decodeSize = DecodeSize(codec, targetStoredLongEdge);
        var scaled = decodeSize.Width < stored.Width || decodeSize.Height < stored.Height ||
                     codec.EncodedFormat == SKEncodedImageFormat.Jpeg;
        var pixelLimit = scaled ? MaxDecodedPixels : MaxUnscaledDecodedPixels;
        if ((long)decodeSize.Width * decodeSize.Height > pixelLimit)
        {
            throw new InvalidOperationException(
                $"Attachment '{path}': the image has {stored.Width}x{stored.Height} pixels; decoding it needs " +
                $"{decodeSize.Width}x{decodeSize.Height}, above the limit of {pixelLimit} pixels. Nothing was " +
                "sent.");
        }

        DecodeGate.Wait();
        try
        {
            return Downscale(path, codec, mediaType, origin, swapsAxes, decodeSize, sourceWidth, sourceHeight, width,
                height, jpegQuality);
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    /// <summary>Decodes, turns upright, resizes and encodes; runs under <see cref="DecodeGate" />.</summary>
    private static Result Downscale(string path, SKCodec codec, string mediaType, SKEncodedOrigin origin,
        bool swapsAxes, SKSizeI decodeSize, int sourceWidth, int sourceHeight, int width, int height, int jpegQuality)
    {
        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888,
            SKAlphaType.Premul);
        using var decoded = new SKBitmap(decodeInfo);
        var status = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (status == SKCodecResult.IncompleteInput)
        {
            // A cut-off upload decodes with its missing rows filled in; the model would read half a receipt.
            throw new InvalidOperationException(
                $"Attachment '{path}' is an incomplete {mediaType} (its data ends early). Nothing was sent.");
        }

        if (status != SKCodecResult.Success)
        {
            throw new InvalidOperationException(
                $"Attachment '{path}' could not be decoded as {mediaType} ({status}). Nothing was sent.");
        }

        decoded.SetImmutable();
        using var source = SKImage.FromBitmap(decoded);
        using var target = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        {
            // White first: a transparent PNG is flattened on white, not on black.
            canvas.Clear(SKColors.White);
            canvas.SetMatrix(OrientationMatrix(origin, width, height));
            var drawWidth = swapsAxes ? height : width;
            var drawHeight = swapsAxes ? width : height;
            using var paint = new SKPaint();
            canvas.DrawImage(source, SKRect.Create(drawWidth, drawHeight),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            canvas.Flush();
        }

        using var encoded = target.Encode(SKEncodedImageFormat.Jpeg, jpegQuality) ??
                            throw new InvalidOperationException(
                                $"Attachment '{path}' could not be encoded as JPEG. Nothing was sent.");
        return new Result(encoded.ToArray(), LlmAttachmentLoader.JpegMediaType, sourceWidth, sourceHeight, width,
            height, true);
    }

    /// <summary>
    ///     The upright size with the long edge at <paramref name="maxDimension" /> and the aspect ratio kept (the short
    ///     edge rounded, at least 1).
    /// </summary>
    internal static (int Width, int Height) TargetSize(int sourceWidth, int sourceHeight, int maxDimension)
    {
        if (sourceWidth >= sourceHeight)
        {
            return (maxDimension,
                Math.Max(1, (int)Math.Round((double)sourceHeight * maxDimension / sourceWidth,
                    MidpointRounding.AwayFromZero)));
        }

        return (Math.Max(1, (int)Math.Round((double)sourceWidth * maxDimension / sourceHeight,
            MidpointRounding.AwayFromZero)), maxDimension);
    }

    /// <summary>Whether the EXIF orientation turns the stored image by 90 degrees (width and height swap).</summary>
    internal static bool SwapsAxes(SKEncodedOrigin origin)
    {
        return origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;
    }

    /// <summary>
    ///     The decode size: the smallest of the codec's scales (1/8 steps for JPEG, only 1/1 for PNG and WebP) whose
    ///     long edge is at least <paramref name="targetLongEdge" />, so the resize only ever shrinks.
    /// </summary>
    private static SKSizeI DecodeSize(SKCodec codec, int targetLongEdge)
    {
        var full = codec.Info.Size;
        for (var eighths = 1; eighths < 8; eighths++)
        {
            var scaled = codec.GetScaledDimensions(eighths / 8f);
            if (scaled.Width <= full.Width && scaled.Height <= full.Height &&
                Math.Max(scaled.Width, scaled.Height) >= targetLongEdge)
            {
                return scaled;
            }
        }

        return full;
    }

    /// <summary>
    ///     The matrix that draws the stored image (drawn into a rectangle of the stored orientation) upright into a
    ///     <paramref name="width" /> x <paramref name="height" /> target, for the eight EXIF orientations.
    /// </summary>
    internal static SKMatrix OrientationMatrix(SKEncodedOrigin origin, int width, int height)
    {
        // Rows: [scaleX skewX transX; skewY scaleY transY]; a stored point (x, y) goes to
        // (scaleX*x + skewX*y + transX, skewY*x + scaleY*y + transY).
        return origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, width, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, width, -1, 0, height, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, height, 0, 0, 1),
            _ => SKMatrix.Identity
        };
    }
}
