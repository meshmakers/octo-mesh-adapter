using SkiaSharp;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>Real pictures for the image attachment tests, drawn and decoded with SkiaSharp.</summary>
internal static class TestImages
{
    /// <summary>The committed 3072x4096 receipt photo (synthetic, no personal data; see make-receipt-photo.sh).</summary>
    internal static byte[] ReceiptPhoto()
    {
        return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Resources", "Images",
            "receipt-photo-3072x4096.jpg"));
    }

    /// <summary>A JPEG of the given size, grey unless <paramref name="draw" /> paints it.</summary>
    internal static byte[] Jpeg(int width, int height, Action<SKCanvas, int, int>? draw = null, int quality = 90)
    {
        return Encode(width, height, SKEncodedImageFormat.Jpeg, draw ?? Grey, quality, SKAlphaType.Opaque);
    }

    /// <summary>A PNG of the given size; transparent where <paramref name="draw" /> paints nothing.</summary>
    internal static byte[] Png(int width, int height, Action<SKCanvas, int, int> draw)
    {
        return Encode(width, height, SKEncodedImageFormat.Png, draw, 100, SKAlphaType.Premul);
    }

    /// <summary>A WebP of the given size, grey unless <paramref name="draw" /> paints it.</summary>
    internal static byte[] Webp(int width, int height, Action<SKCanvas, int, int>? draw = null)
    {
        return Encode(width, height, SKEncodedImageFormat.Webp, draw ?? Grey, 90, SKAlphaType.Premul);
    }

    /// <summary>The left half red, the right half blue.</summary>
    internal static void RedLeftBlueRight(SKCanvas canvas, int width, int height)
    {
        using var red = new SKPaint { Color = SKColors.Red };
        using var blue = new SKPaint { Color = SKColors.Blue };
        canvas.DrawRect(0, 0, width / 2f, height, red);
        canvas.DrawRect(width / 2f, 0, width / 2f, height, blue);
    }

    /// <summary>The top-left quadrant red, the rest blue.</summary>
    internal static void RedTopLeftQuadrant(SKCanvas canvas, int width, int height)
    {
        using var red = new SKPaint { Color = SKColors.Red };
        canvas.Clear(SKColors.Blue);
        canvas.DrawRect(0, 0, width / 2f, height / 2f, red);
    }

    /// <summary>
    ///     <paramref name="jpeg" /> with an EXIF APP1 segment right after the start marker that holds only the
    ///     orientation tag (0x0112) — how a phone stores a portrait photo as landscape pixels (6 = turn 90° clockwise
    ///     to view).
    /// </summary>
    internal static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // big-endian TIFF header, IFD0 at offset 8
            0x00, 0x01, // one entry
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, // tag 0x0112, SHORT, count 1
            (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00, // the value, padded to four bytes
            0x00, 0x00, 0x00, 0x00 // no next IFD
        ];
        byte[] exifHeader = [(byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00];
        var length = 2 + exifHeader.Length + tiff.Length;
        var app1 = new List<byte> { 0xFF, 0xE1, (byte)(length >> 8), (byte)length };
        app1.AddRange(exifHeader);
        app1.AddRange(tiff);

        Assert.True(jpeg[0] == 0xFF && jpeg[1] == 0xD8, "not a JPEG");
        return [.. jpeg[..2], .. app1, .. jpeg[2..]];
    }

    /// <summary>The decoded picture of base64 text the provider got.</summary>
    internal static SKBitmap Decode(string base64)
    {
        return SKBitmap.Decode(Convert.FromBase64String(base64)) ??
               throw new InvalidOperationException("The sent image could not be decoded.");
    }

    /// <summary>Whether <paramref name="color" /> is within <paramref name="tolerance" /> of the expected RGB.</summary>
    internal static bool IsNear(SKColor color, byte red, byte green, byte blue, int tolerance = 40)
    {
        return Math.Abs(color.Red - red) <= tolerance && Math.Abs(color.Green - green) <= tolerance &&
               Math.Abs(color.Blue - blue) <= tolerance;
    }

    private static void Grey(SKCanvas canvas, int width, int height)
    {
        canvas.Clear(new SKColor(0x80, 0x80, 0x80));
    }

    private static byte[] Encode(int width, int height, SKEncodedImageFormat format,
        Action<SKCanvas, int, int> draw, int quality, SKAlphaType alphaType)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alphaType));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            draw(canvas, width, height);
        }

        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }
}
