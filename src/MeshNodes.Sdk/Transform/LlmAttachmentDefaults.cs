namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Default limits of the image and PDF attachments of <see cref="AnthropicAiQueryNodeConfiguration"/> and
/// <see cref="LlmQueryNodeConfiguration"/> (<c>attachmentPaths</c>). They stay within the limits of the Anthropic
/// Messages API, which counts base64 characters (a third more than the bytes): at most 5 MB per image, at most 32 MB
/// per request and 100 PDF pages per request for the models with the smallest context window.
/// </summary>
public static class LlmAttachmentDefaults
{
    /// <summary>Default of <c>maxAttachments</c>: how many images and PDFs one query may send.</summary>
    public const int MaxAttachments = 20;

    /// <summary>
    /// Default of <c>maxAttachmentBytes</c>: the largest single attachment, decoded, in bytes (3.75 MiB, which is 5 MiB as
    /// base64 — the Messages API's image limit).
    /// </summary>
    public const int MaxAttachmentBytes = 3 * 1024 * 1024 + 768 * 1024;

    /// <summary>Default of <c>maxTotalAttachmentBytes</c>: all attachments of one query, decoded, in bytes (20 MiB).</summary>
    public const int MaxTotalAttachmentBytes = 20 * 1024 * 1024;

    /// <summary>Default of <c>maxPdfPages</c>: the most PDF pages one query may send, all PDFs together.</summary>
    public const int MaxPdfPages = 100;
}
