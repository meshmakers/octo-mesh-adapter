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
///     media type comes from the bytes (JPEG, PNG, PDF); every other type, a limit exceeded or a PDF the provider
///     does not take fails with an <see cref="InvalidOperationException" /> naming the path. A PDF is counted, not
///     rendered: its pages are read from the document structure. Only path, type and size are logged.
/// </summary>
internal static class LlmAttachmentLoader
{
    internal const string JpegMediaType = "image/jpeg";
    internal const string PngMediaType = "image/png";
    internal const string PdfMediaType = "application/pdf";

    /// <summary>
    ///     The attachments in the order of the paths (array items in their order), as <see cref="DataContent" />;
    ///     empty without attachment paths.
    /// </summary>
    public static IReadOnlyList<DataContent> Load(LlmQueryOptions options, IDataContext dataContext,
        INodeContext nodeContext)
    {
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
        long totalBytes = 0;
        var totalPdfPages = 0;
        foreach (var (path, text) in items)
        {
            // The decoded size follows from the base64 text, so an oversized item is refused before it is decoded.
            var payload = Payload(path, text);
            var size = DecodedLength(payload);
            if (size > options.MaxAttachmentBytes)
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}': {size} bytes exceed the limit maxAttachmentBytes = " +
                    $"{options.MaxAttachmentBytes}. Nothing was sent.");
            }

            var bytes = Decode(path, payload);

            totalBytes += bytes.Length;
            if (totalBytes > options.MaxTotalAttachmentBytes)
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}': the attachments reach {totalBytes} bytes, above the limit " +
                    $"maxTotalAttachmentBytes = {options.MaxTotalAttachmentBytes}. Nothing was sent.");
            }

            var mediaType = DetectMediaType(bytes);
            if (mediaType is not (JpegMediaType or PngMediaType or PdfMediaType))
            {
                throw new InvalidOperationException(
                    $"Attachment '{path}' is {mediaType}; only JPEG, PNG and PDF can be sent. Nothing was sent.");
            }

            if (mediaType == PdfMediaType)
            {
                if (!options.SupportsPdfAttachments)
                {
                    throw new InvalidOperationException(
                        $"Attachment '{path}' is a PDF, which the provider of {options.NodeDisplayName} does not take " +
                        "(OpenAI-compatible endpoints get images only). Nothing was sent.");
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
            else
            {
                nodeContext.Info(string.Create(CultureInfo.InvariantCulture,
                    $"Attachment '{path}': {mediaType}, {bytes.Length} bytes"));
            }

            attachments.Add(new DataContent(bytes, mediaType));
        }

        return attachments;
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
    ///     The media type the bytes start with: JPEG, PNG, PDF (header within the first 1024 bytes, as the PDF
    ///     specification allows), or a name for what is refused (GIF, WebP, TIFF, BMP, ZIP, text, unknown). The fixed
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
            return "image/webp";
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
