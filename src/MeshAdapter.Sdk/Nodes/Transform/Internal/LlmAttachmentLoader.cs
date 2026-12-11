using System.Globalization;
using System.Text.Json;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.AI;
using UglyToad.PdfPig;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     Reads the image and PDF attachments of an LLM query (<see cref="LlmQueryOptions.AttachmentPaths" />) from the
///     data context, before any call: base64 text (or a <c>data:</c> URL) per value, or an array of such texts. The
///     media type comes from the bytes (JPEG, PNG, WebP, PDF); every other type, a limit exceeded or a PDF the
///     provider is not allowed to get (<see cref="LlmQueryOptions.SupportsPdfAttachments" />) fails with an <see cref="InvalidOperationException" /> naming the path. An image
///     larger than <see cref="LlmQueryOptions.MaxImageDimension" /> is downscaled first
///     (<see cref="LlmImageDownscaler" />), and the per-item and total limits apply to the bytes actually
///     sent. A PDF is counted, not rendered: its pages are read from the document structure. Only path, type, size
///     and dimensions are logged.
/// </summary>
internal static class LlmAttachmentLoader
{
    internal const string JpegMediaType = "image/jpeg";
    internal const string PngMediaType = "image/png";
    internal const string WebpMediaType = "image/webp";
    internal const string PdfMediaType = "application/pdf";

    /// <summary>
    ///     The attachments in the order of the paths (array items in their order), as <see cref="DataContent" />;
    ///     empty without attachment paths.
    /// </summary>
    public static IReadOnlyList<DataContent> Load(LlmQueryOptions options, IDataContext dataContext,
        INodeContext nodeContext)
    {
        ValidateImageOptions(options);
        if (options.AttachmentPaths is not { Length: > 0 })
        {
            return [];
        }

        var items = new List<(string Path, string Base64)>();
        foreach (var path in options.AttachmentPaths)
        {
            var kind = dataContext.GetKind(path);
            switch (kind)
            {
                case DataKind.Undefined or DataKind.Null:
                    nodeContext.Warning($"Attachment path '{path}' has no value; nothing is attached from it.");
                    break;
                case DataKind.String:
                    items.Add((path, dataContext.Get<string>(path) ?? string.Empty));
                    break;
                case DataKind.Array:
                    var array = dataContext.Get<object?>(path) is JsonElement { ValueKind: JsonValueKind.Array } element
                        ? element
                        : throw new InvalidOperationException($"Attachment path '{path}' could not be read as an array.");
                    var index = 0;
                    foreach (var entry in array.EnumerateArray())
                    {
                        var entryPath = $"{path}[{index++}]";
                        if (entry.ValueKind != JsonValueKind.String)
                        {
                            throw new InvalidOperationException(
                                $"Attachment '{entryPath}' is {entry.ValueKind}, not base64 text.");
                        }

                        items.Add((entryPath, entry.GetString()!));
                    }

                    break;
                default:
                    throw new InvalidOperationException(
                        $"Attachment path '{path}' holds a value of kind {kind}; expected base64 text or an array of it.");
            }
        }

        if (items.Count > options.MaxAttachments)
        {
            throw new InvalidOperationException(
                $"Attachments at {string.Join(", ", options.AttachmentPaths.Select(p => $"'{p}'"))}: {items.Count} " +
                $"items exceed the limit maxAttachments = {options.MaxAttachments}. Nothing was sent.");
        }

        var attachments = new List<DataContent>(items.Count);
        var maxImageDimension = options.MaxImageDimension is > 0 and var dimension ? dimension : 0;
        long totalBytes = 0;
        var totalPdfPages = 0;
        foreach (var (path, text) in items)
        {
            // The decoded size follows from the base64 text, so an oversized item is refused before it is decoded.
            // Without downscaling that is the per-item limit; with it the bytes sent are checked after the
            // downscale, and before it only the total bounds what is decoded at all.
            var payload = Payload(path, text);
            var size = DecodedLength(payload);
            var (inputLimitName, inputLimit) = maxImageDimension > 0
                ? ("maxTotalAttachmentBytes", Math.Max(options.MaxAttachmentBytes, options.MaxTotalAttachmentBytes))
                : ("maxAttachmentBytes", options.MaxAttachmentBytes);
            if (size > inputLimit)
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}': {size} bytes exceed the limit {inputLimitName} = {inputLimit}. " +
                    "Nothing was sent.");
            }

            var input = Decode(path, payload);
            var inputType = DetectMediaType(input);
            if (inputType is not (JpegMediaType or PngMediaType or WebpMediaType or PdfMediaType))
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}' is {inputType}; only JPEG, PNG, WebP and PDF can be sent. Nothing was sent.");
            }

            var image = inputType != PdfMediaType && maxImageDimension > 0
                ? LlmImageDownscaler.Process(path, input, inputType, maxImageDimension, options.ImageJpegQuality)
                : null;
            var bytes = image?.Bytes ?? input;
            var mediaType = image?.MediaType ?? inputType;
            if (bytes.Length > options.MaxAttachmentBytes)
            {
                throw new InvalidOperationException(image is { Downscaled: true }
                    ? $"Attachment '{path}': {bytes.Length} bytes after downscaling (from {input.Length} bytes) " +
                      $"exceed the limit maxAttachmentBytes = {options.MaxAttachmentBytes}. Nothing was sent."
                    : $"Attachment '{path}': {bytes.Length} bytes exceed the limit maxAttachmentBytes = " +
                      $"{options.MaxAttachmentBytes}. Nothing was sent.");
            }

            totalBytes += bytes.Length;
            if (totalBytes > options.MaxTotalAttachmentBytes)
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}': the attachments reach {totalBytes} bytes, above the limit " +
                    $"maxTotalAttachmentBytes = {options.MaxTotalAttachmentBytes}. Nothing was sent.");
            }

            if (mediaType == PdfMediaType)
            {
                if (!options.SupportsPdfAttachments)
                {
                    throw new InvalidOperationException(
                        $"Attachment '{path}' is a PDF, which {options.NodeDisplayName} sends to an OpenAI-compatible " +
                        "endpoint only with the option allowPdfAttachments: true (the endpoint and model must read " +
                        "PDF files). Nothing was sent.");
                }

                // The Messages API limits the pages of a request, so the pages of all PDFs count together.
                var pages = CountPdfPages(path, bytes);
                totalPdfPages += pages;
                if (totalPdfPages > options.MaxPdfPages)
                {
                    throw new InvalidOperationException(pages == totalPdfPages
                        ? $"Attachment '{path}': the PDF has {pages} pages, above the limit maxPdfPages = " +
                          $"{options.MaxPdfPages}. Nothing was sent."
                        : $"Attachment '{path}': the PDFs reach {totalPdfPages} pages, above the limit " +
                          $"maxPdfPages = {options.MaxPdfPages}. Nothing was sent.");
                }

                nodeContext.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Attachment '{path}': {mediaType}, {bytes.Length} bytes, {pages} page(s)"));
            }
            else if (image is { Downscaled: true })
            {
                nodeContext.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Attachment '{path}': {mediaType}, {bytes.Length} bytes, {image.Width}x{image.Height} px, " +
                    $"downscaled from {inputType}, {input.Length} bytes, {image.SourceWidth}x{image.SourceHeight} px " +
                    $"(maxImageDimension = {maxImageDimension})"));
            }
            else if (image != null)
            {
                nodeContext.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Attachment '{path}': {mediaType}, {bytes.Length} bytes, {image.Width}x{image.Height} px"));
            }
            else
            {
                nodeContext.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Attachment '{path}': {mediaType}, {bytes.Length} bytes"));
            }

            // A PDF carries a file name: the Chat Completions API sends it as a file part, which needs one.
            attachments.Add(mediaType == PdfMediaType
                ? new DataContent(bytes, mediaType) { Name = PdfFileName(path) }
                : new DataContent(bytes, mediaType));
        }

        return attachments;
    }

    /// <summary>
    ///     The file name a PDF is sent with: its data path without the leading <c>$.</c>, every character other than
    ///     a letter, a digit, <c>-</c> or <c>_</c> as <c>_</c>, at most 64 characters, with <c>.pdf</c>
    ///     (<c>$.upload.scans[1]</c> becomes <c>upload_scans_1.pdf</c>). It names where the document came from and
    ///     carries nothing of its content.
    /// </summary>
    internal static string PdfFileName(string path)
    {
        var name = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$');
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            var keep = char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
            if (keep || (builder.Length > 0 && builder[^1] != '_'))
            {
                builder.Append(keep ? c : '_');
            }
        }

        var stem = builder.ToString().Trim('_');
        if (stem.Length > 64)
        {
            stem = stem[..64].TrimEnd('_');
        }

        return (stem.Length == 0 ? "document" : stem) + ".pdf";
    }

    /// <summary>
    ///     A negative <see cref="LlmQueryOptions.MaxImageDimension" /> or a JPEG quality outside 1-100 is a
    ///     configuration error naming the option.
    /// </summary>
    internal static void ValidateImageOptions(LlmQueryOptions options)
    {
        if (options.MaxImageDimension is < 0)
        {
            throw new ArgumentException(
                $"maxImageDimension of {options.NodeDisplayName} is {options.MaxImageDimension}; it must be a long " +
                "edge in pixels, or 0 to send images unchanged.", "maxImageDimension");
        }

        if (options.ImageJpegQuality is < 1 or > 100)
        {
            throw new ArgumentException(
                $"imageJpegQuality of {options.NodeDisplayName} is {options.ImageJpegQuality}; it must be between 1 " +
                "and 100.", "imageJpegQuality");
        }
    }

    /// <summary>The base64 text without a <c>data:</c> URL prefix (its declared type is ignored).</summary>
    internal static string Payload(string path, string text)
    {
        var payload = text.AsSpan().Trim();
        if (payload.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = payload.IndexOf(',');
            if (comma < 0 || !payload[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Attachment '{path}' is a data URL without base64 content.");
            }

            payload = payload[(comma + 1)..];
        }

        if (payload.IsEmpty)
        {
            throw new InvalidOperationException($"Attachment '{path}' is empty.");
        }

        return payload.ToString();
    }

    /// <summary>
    ///     The number of bytes base64 text decodes to: three per four characters, less the padding; white space does
    ///     not count. Exact for valid base64; invalid text fails later in <see cref="Decode" />.
    /// </summary>
    internal static long DecodedLength(string payload)
    {
        long characters = 0;
        var padding = 0;
        foreach (var c in payload)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            characters++;
            padding = c == '=' ? padding + 1 : 0;
        }

        return characters / 4 * 3 - Math.Min(padding, 2);
    }

    /// <summary>The bytes of base64 text (see <see cref="Payload" />).</summary>
    internal static byte[] Decode(string path, string payload)
    {
        try
        {
            return Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"Attachment '{path}' is not valid base64 text.");
        }
    }

    /// <summary>
    ///     The media type the bytes start with: JPEG, PNG, WebP, PDF (header within the first 1024 bytes, as the PDF
    ///     specification allows), or a name for what is refused (GIF, TIFF, BMP, ZIP, text, unknown). The fixed
    ///     signatures are checked before the PDF header is searched, so a file that only quotes <c>%PDF-</c> near its
    ///     start is named by its own type.
    /// </summary>
    internal static string DetectMediaType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return JpegMediaType;
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return PngMediaType;
        }

        ReadOnlySpan<byte> pdfMarker = "%PDF-"u8;
        if (bytes.StartsWith(pdfMarker))
        {
            return PdfMediaType;
        }

        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
        {
            return WebpMediaType;
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x49, 0x49, 0x2A, 0x00]) ||
            bytes.StartsWith((ReadOnlySpan<byte>)[0x4D, 0x4D, 0x00, 0x2A]))
        {
            return "image/tiff";
        }

        if (bytes.StartsWith("PK\u0003\u0004"u8))
        {
            return "application/zip";
        }

        // "BM" alone is too common a start of text; a bitmap's DIB header size at offset 14 is one of a few values.
        if (bytes.Length >= 18 && bytes.StartsWith("BM"u8) &&
            BitConverter.ToUInt32(bytes[14..18]) is 12 or 40 or 52 or 56 or 64 or 108 or 124)
        {
            return "image/bmp";
        }

        if (bytes[..Math.Min(bytes.Length, 1024 + pdfMarker.Length)].IndexOf(pdfMarker) >= 0)
        {
            return PdfMediaType;
        }

        var sample = bytes[..Math.Min(bytes.Length, 512)];
        foreach (var b in sample)
        {
            if (b < 0x09 || (b > 0x0D && b < 0x20))
            {
                return "unknown binary content";
            }
        }

        return "text/plain";
    }

    /// <summary>The page count of a PDF, read from its page tree (no page is rendered).</summary>
    private static int CountPdfPages(string path, byte[] bytes)
    {
        try
        {
            using var document = PdfDocument.Open(bytes);
            return document.NumberOfPages;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Attachment '{path}' starts like a PDF but could not be read as one: {ex.Message}");
        }
    }
}
