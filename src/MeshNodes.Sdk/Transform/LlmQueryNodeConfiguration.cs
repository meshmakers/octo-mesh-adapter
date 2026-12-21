using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Queries an LLM with pipeline data, optionally with MCP tools. Provider-agnostic by design; the
/// providers available today are listed in <see cref="LlmProvider"/>. Settings that fail their rule
/// (response format, temperature, tool-result cap) are refused when the pipeline definition is read.
/// The provider's endpoint is not a node setting: it comes with the API key from the AiConfiguration
/// (its optional sealed providerEndpoint: URL and key), so the key and the place it is sent to are
/// configured together.
/// </summary>
/// <remarks>
/// The configuration shape is lifted from the LlmQuery prototype by Philipp Schwaab and carries the
/// options of <c>AnthropicAiQuery@1</c>, except the inline API key and the old delegation flag.
/// </remarks>
[NodeName("LlmQuery", 1)]
public record LlmQueryNodeConfiguration : SourceTargetPathNodeConfiguration
{
    /// <summary>The system prompt of a node that sets none and uses no prompt template.</summary>
    public const string DefaultSystemPrompt =
        "You are a helpful AI assistant that extracts specific information from documents. Always provide accurate, structured responses based only on the information provided.";

    /// <summary>The cap of <see cref="MaxToolResultChars"/> when none is set.</summary>
    public const int DefaultMaxToolResultChars = 50_000;

    private LlmProvider _provider = LlmProvider.Anthropic;
    private LlmKeySource _keySource = LlmKeySource.Configured;
    private double? _temperature;
    private string _responseFormat = "json";
    private int _maxToolResultChars = DefaultMaxToolResultChars;
    private string _schemaEnforcement = LlmSchemaEnforcement.Provider;

    // ---- Connection group ----

    /// <summary>
    /// LLM provider. Anthropic (default) uses the Anthropic Messages API; OpenAiCompatible uses the OpenAI
    /// Chat Completions API and needs the providerEndpoint of the AiConfiguration.
    /// </summary>
    [PropertyGroup("Connection")]
    public LlmProvider Provider
    {
        get => _provider;
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentException(
                    $"Unknown provider value '{(int)value}'. Use one of: {string.Join(", ", Enum.GetNames<LlmProvider>())}.",
                    nameof(value));
            }

            _provider = value;
        }
    }

    /// <summary>
    /// Well-known name of the AiConfiguration entity that holds the API key and, optionally, the
    /// sealed provider endpoint (providerEndpoint: URL and its own key), which both providers use and
    /// OpenAiCompatible requires. Only Anthropic falls back to https://api.anthropic.com with apiKey when it
    /// is unset. Its aiModel is the default model, used when neither the node's <see cref="Model"/> nor the prompt
    /// template names one. A maxTokens, temperature or mcpServerUrl set there wins over the node's own value.
    /// </summary>
    [PropertyGroup("Connection", 1)]
    public string? ApiKeyConfigurationName { get; set; }

    /// <summary>
    /// Where the right to call the model comes from. <see cref="LlmKeySource.Configured"/> (default): the key and
    /// endpoint of the AiConfiguration named by <see cref="ApiKeyConfigurationName"/>.
    /// <see cref="LlmKeySource.Central"/>: the central Meshmakers key through the AI service's LLM gateway
    /// (adapter setting <c>Adapter:LlmGatewayUrl</c>), which meters every call against the tenant's monthly cap.
    /// The node then sends no key: only <see cref="LlmProvider.Anthropic"/> is allowed, and a named
    /// AiConfiguration may supply model, maxTokens, temperature and mcpServerUrl but must not set apiKey, baseUrl
    /// or providerEndpoint; a conflict fails the node before any model request. An undefined value is refused, so it
    /// can never fall back to the Configured path.
    /// </summary>
    [PropertyGroup("Connection", 2)]
    public LlmKeySource KeySource
    {
        get => _keySource;
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentException(
                    $"Unknown keySource value '{(int)value}'. Use one of: {string.Join(", ", Enum.GetNames<LlmKeySource>())}.",
                    nameof(value));
            }

            _keySource = value;
        }
    }

    // ---- AI Configuration group ----

    /// <summary>
    /// Model identifier as the provider expects it (on Microsoft Foundry and Azure OpenAI the deployment
    /// name). Order, most specific first: this value, then the prompt template's model, then the AiConfiguration's
    /// aiModel as the default. Set it to use another model with the same AiConfiguration and key; leave it unset to
    /// use the configuration's aiModel. The run logs the model it uses and where it came from.
    /// </summary>
    [PropertyGroup("AI Configuration")]
    public string? Model { get; set; }

    /// <summary>
    /// Well-known name of a System.Ai/AiPromptTemplate that supplies system prompt, question, model,
    /// temperature and maxTokens. Inline question and systemPrompt override its texts.
    /// </summary>
    [PropertyGroup("AI Configuration", 1)]
    public string? PromptTemplateName { get; set; }

    /// <summary>
    /// The task or question for the model. Wins over the user template of a prompt template.
    /// </summary>
    [PropertyGroup("AI Configuration", 2, "textarea")]
    public string? Question { get; set; }

    /// <summary>
    /// System prompt setting role and rules for the model. Null without a prompt template = the default
    /// system prompt; an empty one sends no system prompt.
    /// </summary>
    [PropertyGroup("AI Configuration", 3, "textarea")]
    public string? SystemPrompt { get; set; }

    /// <summary>
    /// Maximum tokens in the response (default 4096). A prompt template or the AiConfiguration wins.
    /// </summary>
    [PropertyGroup("AI Configuration", 4)]
    public int MaxTokens { get; set; } = 4096;

    /// <summary>
    /// Sampling temperature (0.0-2.0: Anthropic accepts 0-1, OpenAI-compatible endpoints 0-2; the provider
    /// refuses what it does not accept). Null (default) = not sent, the model's own default applies. A
    /// prompt template or the AiConfiguration wins. A model that rejects the temperature is asked once
    /// more without it, with a warning. A value outside 0.0-2.0 is refused.
    /// </summary>
    [PropertyGroup("AI Configuration", 5)]
    public double? Temperature
    {
        get => _temperature;
        set
        {
            if (value is not null and not (>= 0.0 and <= 2.0))
            {
                throw new ArgumentException($"temperature must be between 0.0 and 2.0, not {value}.", nameof(value));
            }

            _temperature = value;
        }
    }

    /// <summary>
    /// Sends the main content (path) as its own block with a prompt-cache breakpoint. Anthropic only; no
    /// effect with OpenAiCompatible.
    /// </summary>
    [PropertyGroup("AI Configuration", 6)]
    public bool CacheSource { get; set; }

    // ---- Paths group ----

    /// <summary>
    /// Additional data paths whose values are appended to the prompt as context.
    /// </summary>
    [PropertyGroup("Paths", 0, "jsonpath")]
    public string[]? DataPaths { get; set; }

    /// <summary>
    /// Optional data paths whose values are sent to the model as images or PDF documents, e.g.
    /// <c>["$.Upload.Content"]</c>, so the model reads a photo or a scanned page itself when text recognition gives
    /// no usable text. A value is base64 text (a <c>data:</c> URL is accepted too) or an array of such texts. The
    /// type comes from the bytes, never from a file name: JPEG, PNG and WebP go as images (a large one downscaled, see
    /// <see cref="MaxImageDimension"/>), PDF as a native document
    /// (text layer and page images, no rendering in the adapter); anything else fails the node, naming the path
    /// and the detected type. A path without a value is skipped with a warning. Nothing is sent when a limit
    /// (<see cref="MaxAttachments"/>, <see cref="MaxAttachmentBytes"/>, <see cref="MaxTotalAttachmentBytes"/>,
    /// <see cref="MaxPdfPages"/>) is exceeded by the bytes to be sent. Only path, type, size and dimensions are logged, never
    /// the content.
    /// With provider <see cref="LlmProvider.OpenAiCompatible"/> images go as image parts (the endpoint must accept
    /// them); a PDF goes as a file part only with <see cref="AllowPdfAttachments"/>, otherwise it fails the node
    /// before the call.
    /// </summary>
    [PropertyGroup("Attachments", 0, "jsonpath")]
    public string[]? AttachmentPaths { get; set; }

    /// <summary>
    /// The most attachments one query may send (default <see cref="LlmAttachmentDefaults.MaxAttachments"/>).
    /// </summary>
    [PropertyGroup("Attachments", 1)]
    public int MaxAttachments { get; set; } = LlmAttachmentDefaults.MaxAttachments;

    /// <summary>
    /// The largest single attachment in bytes, after base64 decoding (default
    /// <see cref="LlmAttachmentDefaults.MaxAttachmentBytes"/>, 3.75 MiB — 5 MiB as base64, the Messages API's image
    /// limit).
    /// </summary>
    [PropertyGroup("Attachments", 2)]
    public int MaxAttachmentBytes { get; set; } = LlmAttachmentDefaults.MaxAttachmentBytes;

    /// <summary>
    /// The sum of all attachments of one query in bytes, after base64 decoding (default
    /// <see cref="LlmAttachmentDefaults.MaxTotalAttachmentBytes"/>, 20 MiB — base64 keeps the request below the
    /// Messages API's 32 MB).
    /// </summary>
    [PropertyGroup("Attachments", 3)]
    public int MaxTotalAttachmentBytes { get; set; } = LlmAttachmentDefaults.MaxTotalAttachmentBytes;

    /// <summary>
    /// The most PDF pages one query may send, all PDF attachments together (default
    /// <see cref="LlmAttachmentDefaults.MaxPdfPages"/>; the Messages API limits the pages of a request).
    /// </summary>
    [PropertyGroup("Attachments", 4)]
    public int MaxPdfPages { get; set; } = LlmAttachmentDefaults.MaxPdfPages;

    /// <summary>
    /// The long edge in pixels an image attachment is downscaled to before it is sent (default
    /// <see cref="LlmAttachmentDefaults.MaxImageDimension"/>, 1568 — the standard resolution tier of the Anthropic
    /// vision models; up to <see cref="LlmAttachmentDefaults.HighResolutionImageDimension"/> is useful on models with
    /// the high-resolution tier). A larger JPEG, PNG or WebP is turned upright (EXIF orientation), resized with its
    /// aspect ratio kept, stripped of metadata, flattened on white and sent as JPEG; a smaller image and every PDF
    /// are sent unchanged. <c>0</c> or <c>null</c> sends every image unchanged; a negative value fails the node.
    /// The attachment limits apply to the bytes actually sent; an original above
    /// <see cref="MaxTotalAttachmentBytes"/> is refused before it is downscaled.
    /// </summary>
    [PropertyGroup("Attachments", 5)]
    public int? MaxImageDimension { get; set; } = LlmAttachmentDefaults.MaxImageDimension;

    /// <summary>
    /// The JPEG quality (1-100) of a downscaled image (default <see cref="LlmAttachmentDefaults.ImageJpegQuality"/>).
    /// </summary>
    [PropertyGroup("Attachments", 6)]
    public int ImageJpegQuality { get; set; } = LlmAttachmentDefaults.ImageJpegQuality;

    /// <summary>
    /// Lets provider <see cref="LlmProvider.OpenAiCompatible"/> send PDF attachments, as a Chat Completions
    /// <c>file</c> part (file name and base64 data; the file name is the attachment's data path, e.g.
    /// <c>upload_scan.pdf</c>). Default <c>false</c>: a PDF fails the node before the call. Not every
    /// OpenAI-compatible endpoint reads PDF files; one that refuses the file part (HTTP 400) fails the node with a
    /// message saying so. <see cref="MaxPdfPages"/> applies. Ignored with provider
    /// <see cref="LlmProvider.Anthropic"/>, which always takes PDFs.
    /// </summary>
    [PropertyGroup("Attachments", 7)]
    public bool AllowPdfAttachments { get; set; }

    /// <summary>
    /// Path to a conversation history array of {role, content} entries,
    /// included as previous messages for multi-turn calls.
    /// </summary>
    [PropertyGroup("Paths", 1, "jsonpath")]
    public string? ConversationHistoryPath { get; set; }

    // ---- Output group ----

    /// <summary>
    /// Response format: "json" (default) or "text". Any other value is refused.
    /// </summary>
    [PropertyGroup("Output")]
    public string ResponseFormat
    {
        get => _responseFormat;
        set
        {
            if (value == null)
            {
                _responseFormat = "json";
                return;
            }

            if (!string.Equals(value, "json", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(value, "text", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Unknown responseFormat '{value}'. Use json or text.", nameof(value));
            }

            _responseFormat = value;
        }
    }

    /// <summary>
    /// Whether to additionally write the raw model response to RawResponseOutputPath.
    /// </summary>
    [PropertyGroup("Output", 1)]
    public bool IncludeRawResponse { get; set; }

    /// <summary>
    /// Output path for the raw model response (used when IncludeRawResponse is true).
    /// </summary>
    [PropertyGroup("Output", 2, "jsonpath")]
    public string? RawResponseOutputPath { get; set; }

    /// <summary>
    /// Optional example JSON appended to the prompt to guide response shape and field
    /// semantics. Empty = no example.
    /// </summary>
    [PropertyGroup("Output", 3, "code")]
    public string JsonFormatSample { get; set; } = string.Empty;

    /// <summary>
    /// Optional JSON Schema enforced server-side via the provider's structured outputs
    /// (constrained decoding) and validated on the answer. Requires a model with
    /// structured-output support, unless <see cref="SchemaEnforcement"/> is validateOnly.
    /// </summary>
    [PropertyGroup("Output", 4, "code")]
    public string? JsonSchema { get; set; }

    /// <summary>
    /// Bounded repair for answers that violate the JSON schema: up to this many follow-up calls
    /// (default 1, capped at 2, 0 = off), each resending only the broken output plus
    /// the violations - never the original context.
    /// </summary>
    [PropertyGroup("Output", 5)]
    public int MaxJsonRepairAttempts { get; set; } = 1;

    /// <summary>
    /// Who enforces <c>jsonSchema</c>: <c>provider</c> (default, the behaviour before the option) sends
    /// the schema to the provider for constrained decoding and validates the answer client-side as well;
    /// <c>validateOnly</c> sends no schema and no response format to the provider (initial and repair calls) and
    /// relies on the client-side repair, validation and bounded repair calls alone, for a schema the provider
    /// cannot compile. With the Anthropic Messages API a schema over its documented limits (more than 24 optional
    /// or more than 16 union-typed properties) runs as <c>validateOnly</c> by itself, with one Info line naming
    /// the counts. Any other value is refused when the pipeline definition is read. Ignored without
    /// <c>jsonSchema</c>.
    /// </summary>
    [PropertyGroup("Output", 7)]
    public string SchemaEnforcement
    {
        get => _schemaEnforcement;
        set => _schemaEnforcement = LlmSchemaEnforcement.Normalize(value);
    }

    /// <summary>
    /// Path the summed token usage of every call (tool rounds and repair calls included) is written to.
    /// </summary>
    [PropertyGroup("Output", 6, "jsonpath")]
    public string? UsageOutputPath { get; set; }

    // ---- Options group ----

    /// <summary>
    /// Whether to continue the pipeline if the LLM call fails.
    /// </summary>
    [PropertyGroup("Options")]
    public bool ContinueOnError { get; set; }

    // ---- MCP group ----

    /// <summary>
    /// MCP server URL; the AiConfiguration's mcpServerUrl wins over it. Tools are loaded from
    /// {mcpServerUrl}/{tenantId}/mcp. Without an identity (mcpServiceAccountConfigName) no MCP call is made. A
    /// service-account or delegated token is sent only to a server on the adapter's MCP server allow-list
    /// (OCTO_ADAPTER__MCPSERVERALLOWLIST, chart value mcpServerAllowList; empty by default); any other server gets no
    /// call and the query runs without its tools.
    /// </summary>
    [PropertyGroup("MCP", 0)]
    public string? McpServerUrl { get; set; }

    /// <summary>
    /// Well-known name of the ServiceAccountConfiguration the MCP calls authenticate with.
    /// </summary>
    [PropertyGroup("MCP", 1)]
    public string? McpServiceAccountConfigName { get; set; }

    /// <summary>
    /// Whose identity the MCP calls run on: ServiceAccount (default) or Caller, which exchanges the
    /// caller's token for a delegated one (fail-closed; needs a trigger that carries a caller token).
    /// </summary>
    [PropertyGroup("MCP", 2)]
    public NodeExecutionIdentity Identity { get; set; } = NodeExecutionIdentity.ServiceAccount;

    /// <summary>
    /// Optional tool allowlist. Null/empty = all tools of the MCP server are offered (with mcpConfigurationNames: all
    /// tools the McpConfigurations allow). Restricting tools cuts prompt tokens and keeps the model on task.
    /// </summary>
    [PropertyGroup("MCP", 3)]
    public string[]? McpToolNames { get; set; }

    /// <summary>
    /// Maximum tool-call rounds before the query fails (default 10).
    /// No effect when no MCP tools are configured.
    /// </summary>
    [PropertyGroup("MCP", 4)]
    public int MaxToolRounds { get; set; } = 10;

    /// <summary>
    /// Maximum characters (UTF-16 code units) of a single MCP tool result passed back to the model
    /// (default 50000, at least 1). Longer results are cut and marked as truncated.
    /// </summary>
    [PropertyGroup("MCP", 5)]
    public int? MaxToolResultChars
    {
        get => _maxToolResultChars;
        set
        {
            if (value is < 1)
            {
                throw new ArgumentException(
                    $"maxToolResultChars must be at least 1, not {value}.", nameof(value));
            }

            _maxToolResultChars = value ?? DefaultMaxToolResultChars;
        }
    }

    /// <summary>
    /// Well-known names of McpConfigurations (System.Communication) whose MCP servers the node uses, several at once.
    /// Each brings its server URL, its identity and the tools it allows (the ceiling); mcpToolNames narrows across all
    /// of them and can never widen a ceiling. A tool name that more than one server offers is offered as
    /// {configurationName}__{toolName}. When set, mcpServerUrl, the AiConfiguration's mcpServerUrl and
    /// mcpServiceAccountConfigName are ignored (with a warning). The pipeline needs a Uses association to each. A
    /// configuration whose identity is a service account (or the caller, delegated through it) is used only when its
    /// server is on the adapter's MCP server allow-list (OCTO_ADAPTER__MCPSERVERALLOWLIST).
    /// </summary>
    [PropertyGroup("MCP", 6)]
    public string[]? McpConfigurationNames { get; set; }
}
