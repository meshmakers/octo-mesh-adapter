namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Default limits of the image and PDF attachments of <see cref="AnthropicAiQueryNodeConfiguration"/> and
/// <see cref="LlmQueryNodeConfiguration"/> (<c>attachmentPaths</c>). They stay within the limits of the Anthropic
/// Messages API: at most 5 MB per image, at most 32 MB per request (base64 makes a payload a third larger) and
/// 100 PDF pages for the models with the smallest context window.
/// </summary>
public static class LlmAttachmentDefaults
{
    /// <summary>Default of <c>maxAttachments</c>: how many images and PDFs one query may send.</summary>
    public const int MaxAttachments = 20;

    /// <summary>Default of <c>maxAttachmentBytes</c>: the largest single attachment, decoded, in bytes (5 MiB).</summary>
    public const int MaxAttachmentBytes = 5 * 1024 * 1024;

    /// <summary>Default of <c>maxTotalAttachmentBytes</c>: all attachments of one query, decoded, in bytes (20 MiB).</summary>
    public const int MaxTotalAttachmentBytes = 20 * 1024 * 1024;

    /// <summary>Default of <c>maxPdfPages</c>: the most pages one PDF attachment may have.</summary>
    public const int MaxPdfPages = 100;
}
