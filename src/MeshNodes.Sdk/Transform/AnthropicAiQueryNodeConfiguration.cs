using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Configuration for Anthropic AI Query node that uses Claude to extract information from data
/// </summary>
[NodeName("AnthropicAiQuery", 1)]
public record AnthropicAiQueryNodeConfiguration : SourceTargetPathNodeConfiguration
{
    private string _schemaEnforcement = LlmSchemaEnforcement.Provider;

    /// <summary>
    /// Name of the AiConfiguration entity in GlobalConfiguration to load the API key from.
    /// When set, the API key is read from the configuration entity and never exposed in the data context.
    /// Takes precedence over <see cref="ApiKey"/>.
    /// </summary>
    [PropertyGroup("Connection", 0)]
    public string? ApiKeyConfigurationName { get; set; }

    /// <summary>
    /// The Anthropic API key for authentication.
    /// Prefer using <see cref="ApiKeyConfigurationName"/> to avoid exposing the key in pipeline definitions.
    /// </summary>
    [PropertyGroup("Connection", 1, "password")]
    public string? ApiKey { get; set; }

    /// <summary>
    /// Where the right to call the model comes from (AB#8691). <see cref="LlmKeySource.Configured"/> (default):
    /// the tenant's key from <see cref="ApiKeyConfigurationName"/> or <see cref="ApiKey"/>.
    /// <see cref="LlmKeySource.Central"/>: the central Meshmakers key through the AI service's LLM gateway, which
    /// meters every call against the tenant's monthly cap; the node sends no key, <see cref="ApiKey"/> must be
    /// empty, and an AiConfiguration named by <see cref="ApiKeyConfigurationName"/> still supplies model, token
    /// limit, temperature and MCP server URL but never its key or provider endpoint.
    /// </summary>
    [PropertyGroup("Connection", 2)]
    public LlmKeySource KeySource { get; set; } = LlmKeySource.Configured;

    /// <summary>
    /// The Claude model to use (e.g., "claude-sonnet-4-6", "claude-opus-4-1").
    /// Optional on the node when the <c>promptTemplateName</c> template supplies
    /// <c>DefaultModelId</c> or the referenced AiConfiguration supplies <c>aiModel</c>; those values
    /// take precedence, in that order. There is deliberately no hard-coded default model — a pinned model
    /// id goes out of date, so the model must be provided explicitly (node or AiConfiguration).
    /// </summary>
    [PropertyGroup("AI Configuration", 0)]
    public string? Model { get; set; }

    /// <summary>
    ///     Optional well-known name of a <c>System.Ai/AiPromptTemplate</c> entity with
    ///     <c>PromptPurpose</c> <c>KnowledgeGeneration</c> (AB#8498). The node loads its system prompt
    ///     (<c>SystemPromptFragment</c>, plus <c>FewShotExamples</c>), its question (<c>UserTemplate</c>)
    ///     and its model settings (<c>DefaultModelId</c>, <c>Temperature</c>, <c>MaxTokens</c>) from it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The template is handed over like the AiConfiguration of <c>apiKeyConfigurationName</c>:
    ///         the pipeline needs a <c>Uses</c> association to the template entity. The adapter caches
    ///         the configuration when the pipeline is registered, so a changed prompt takes effect after
    ///         the pipeline is redeployed.
    ///     </para>
    ///     <para>
    ///         Precedence: an inline <c>question</c> or <c>systemPrompt</c> overrides the
    ///         template's text. Model, temperature and max tokens come from the template first, then
    ///         from the AiConfiguration, then from the node properties. A named template that is not
    ///         handed over, is not an AiPromptTemplate or is not a KnowledgeGeneration template fails
    ///         the node with an error naming the template.
    ///     </para>
    /// </remarks>
    [PropertyGroup("AI Configuration", 1)]
    public string? PromptTemplateName { get; set; }

    /// <summary>
    ///     The question/prompt to ask the AI about the data. Required unless
    ///     <c>promptTemplateName</c> names a template with a <c>UserTemplate</c>; when set, it
    ///     overrides the template's <c>UserTemplate</c>.
    /// </summary>
    [PropertyGroup("AI Configuration", 2, "textarea")]
    public string? Question { get; set; }

    /// <summary>
    /// Optional context data paths to include in the query (e.g., ["$.ExtractedText", "$.DocumentMetadata"])
    /// </summary>
    [PropertyGroup("Paths", 2, "jsonpath")]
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
    ///     The system prompt used when neither the node nor a prompt template sets one — the text
    ///     this node has always defaulted to.
    /// </summary>
    public const string DefaultSystemPrompt =
        "You are a helpful AI assistant that extracts specific information from documents. Always provide accurate, structured responses based only on the information provided.";

    /// <summary>
    ///     System prompt to set the context for the AI. When set, it overrides the
    ///     <c>SystemPromptFragment</c> of the <c>promptTemplateName</c> template; when neither
    ///     is set, the old default text applies (the behaviour before AB#8498).
    /// </summary>
    [PropertyGroup("AI Configuration", 3, "textarea")]
    public string? SystemPrompt { get; set; }

    /// <summary>
    /// Maximum tokens for the response. A MaxTokens value on the <c>promptTemplateName</c>
    /// template, then a maxTokens value on the referenced AiConfiguration entity take precedence;
    /// this property is the fallback.
    /// </summary>
    [PropertyGroup("AI Configuration", 4)]
    public int MaxTokens { get; set; } = 1000;

    /// <summary>
    /// Temperature for response generation (0.0 to 1.0). A Temperature value on the
    /// <c>promptTemplateName</c> template, then a temperature value on the referenced
    /// AiConfiguration entity take precedence; this property is the fallback.
    /// </summary>
    [PropertyGroup("AI Configuration", 5)]
    public double Temperature { get; set; } = 0.1;

    /// <summary>
    /// Expected response format (e.g., "json", "text")
    /// </summary>
    [PropertyGroup("Output", 0)]
    public string ResponseFormat { get; set; } = "json";

    /// <summary>
    /// Whether to include the raw AI response in the output
    /// </summary>
    [PropertyGroup("Output", 1)]
    public bool IncludeRawResponse { get; set; } = false;

    /// <summary>
    /// Output path for the raw AI response (if IncludeRawResponse is true)
    /// </summary>
    [PropertyGroup("Output", 2, "jsonpath")]
    public string? RawResponseOutputPath { get; set; }

    /// <summary>
    /// Whether to continue processing if the AI query fails
    /// </summary>
    [PropertyGroup("Options", 0)]
    public bool ContinueOnError { get; set; } = false;

    /// <summary>
    /// Optional URL of the OctoMesh MCP server (e.g. "https://localhost:5017").
    /// When set, Claude can use MCP tools to query live OctoMesh data instead of relying on static context.
    /// The tenant ID is appended automatically: {McpServerUrl}/{tenantId}/mcp
    /// The AiConfiguration's McpServerUrl (via apiKeyConfigurationName) takes precedence.
    /// MCP is only called with an identity — <see cref="McpServiceAccountConfigName" /> or delegation to the
    /// caller. Without one the node skips MCP with one warning and runs the query without tools (AB#8685).
    /// That token is sent only to a server on the adapter's MCP server allow-list
    /// (OCTO_ADAPTER__MCPSERVERALLOWLIST, chart value mcpServerAllowList; empty by default); any other server gets
    /// no call and the query runs without tools.
    /// </summary>
    [PropertyGroup("Connection", 1)]
    public string? McpServerUrl { get; set; }

    /// <summary>
    /// Maximum number of tool use rounds to prevent infinite loops (default: 10)
    /// </summary>
    [PropertyGroup("AI Configuration", 6)]
    public int MaxToolRounds { get; set; } = 10;

    /// <summary>
    /// Optional list of MCP tool names to expose to Claude. If set, only these tools are available.
    /// Reduces context size by excluding unused tools (e.g., ["query_entities_simple", "navigate_associations"]).
    /// </summary>
    [PropertyGroup("Connection", 2)]
    public string[]? McpToolNames { get; set; }

    /// <summary>
    /// Optional well-known name of a <c>System.Communication/ServiceAccountConfiguration</c> entity
    /// used to authenticate the MCP tool calls. When set, the node acquires an OAuth2
    /// client-credentials token and sends it as a <c>Authorization: Bearer</c> header on the
    /// <c>{McpServerUrl}/{tenantId}/mcp</c> requests. Required for MCP tools: the MCP server enforces
    /// authentication (AB#4315), so without this setting (or delegation to the caller) the node does not
    /// call MCP at all — it warns once and runs the query without tools (AB#8685). The token is that of
    /// exactly this account (AB#8699); when the configuration yields no token (missing, broken, refused)
    /// the node likewise makes no MCP call, warns once and runs the query without tools.
    /// </summary>
    [PropertyGroup("Connection", 3)]
    public string? McpServiceAccountConfigName { get; set; }

    /// <summary>
    ///     When <c>true</c>, the MCP calls run under the <b>end user's</b> identity instead of the
    ///     service account's: the node exchanges the caller's access token for a delegated one
    ///     (OctoMesh on-behalf-of grant, AB#5026/AB#5031) via
    ///     <see cref="McpServiceAccountConfigName" />, so the MCP server sees the user's own roles
    ///     and data permissions rather than the service account's full <c>octo_api</c> reach.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Requires a trigger that carries a caller token — today <c>FromHttpRequest@2</c> with
    ///         <c>allowAnonymous: false</c>. <b>Fail-closed:</b> with no caller token, or when the
    ///         delegated token cannot be acquired, the node fails; it never falls back to the service
    ///         account and never sends an unauthenticated MCP request. Channel assistants (Teams,
    ///         Signal, e-mail) have no caller and must leave this off.
    ///     </para>
    ///     <para>
    ///         Default <c>false</c> keeps the service-account behaviour: a service account that yields
    ///         no token means no MCP call and a query without tools, never a failed pipeline (AB#8699).
    ///     </para>
    /// </remarks>
    [PropertyGroup("Connection", 4)]
    public bool McpDelegateToCaller { get; set; }

    /// <summary>
    ///     The general execution-identity property (AB#5127). On this node it drives the MCP call
    ///     identity rather than a repository session: <see cref="NodeExecutionIdentity.Caller" />
    ///     delegates to the calling user (on-behalf-of, the same as legacy
    ///     <see cref="McpDelegateToCaller" /> = <c>true</c>); <see cref="NodeExecutionIdentity.ServiceAccount" />
    ///     and <see cref="NodeExecutionIdentity.System" /> use the service account's own token.
    /// </summary>
    /// <remarks>
    ///     The default is <see cref="NodeExecutionIdentity.ServiceAccount" /> — <b>not</b> the
    ///     <see cref="NodeExecutionIdentity.Caller" /> default of the data nodes — because the AI
    ///     node's historical behaviour (<see cref="McpDelegateToCaller" /> absent) is to call MCP as
    ///     the service account. <see cref="McpDelegateToCaller" /> stays supported as an alias:
    ///     setting either it or <c>identity: Caller</c> selects delegation, so both spellings keep
    ///     working.
    /// </remarks>
    [PropertyGroup("Connection", 5)]
    public NodeExecutionIdentity Identity { get; set; } = NodeExecutionIdentity.ServiceAccount;

    /// <summary>
    ///     Whether this node's MCP calls run on the caller's identity (AB#5127 alias resolution):
    ///     <c>true</c> when either the legacy <see cref="McpDelegateToCaller" /> flag is set or
    ///     <see cref="Identity" /> is <see cref="NodeExecutionIdentity.Caller" />. Either "caller"
    ///     spelling wins, so a pipeline can use whichever it likes.
    /// </summary>
    [YamlDotNet.Serialization.YamlIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool DelegatesToCaller =>
        McpDelegateToCaller || Identity == NodeExecutionIdentity.Caller;

    /// <summary>
    /// Optional JSON path to conversation history array.
    /// Each entry should have "role" (user/assistant) and "content" fields.
    /// When set, previous messages are included for multi-turn conversations.
    /// </summary>
    [PropertyGroup("Paths", 3, "jsonpath")]
    public string? ConversationHistoryPath { get; set; }

    /// <summary>
    /// Sample JSON format for structured responses
    /// </summary>
    /// <remarks>
    ///     The default is normalised to "\n": a raw string literal takes the line ends of the source file, so a
    ///     build from a Windows checkout (core.autocrlf) would otherwise send "\r\n" in the prompt.
    /// </remarks>
    [PropertyGroup("Output", 3, "code")]
    public string JsonFormatSample { get; set; } = """
    {
      "transactionDate": "2024-01-15",
      "companyAddress": "Main St, City, Country",
      "grossTotal": 1200.00,
      "netTotal": 1000.00,
      "taxAmount": 200.00
    }
    """.ReplaceLineEndings("\n");

    /// <summary>
    ///     Optional JSON Schema (as a JSON string) the answer must satisfy; only used with
    ///     <c>responseFormat: json</c> (AB#8498). The node requests constrained decoding with the schema,
    ///     validates the parsed answer against it and, if invalid, runs at most
    ///     <c>maxJsonRepairAttempts</c> repair calls that resend only the broken answer, the errors and
    ///     the schema. An answer that stays invalid fails the node with an error naming the violated
    ///     path(s). Without <c>jsonSchema</c> the node behaves as before.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When set, the node (1) asks the API for constrained decoding with the schema
    ///         (<c>output_config.format</c>, structured outputs) unless <see cref="SchemaEnforcement" /> is
    ///         <c>validateOnly</c> or the schema is over the API's documented limits, (2) validates the parsed answer
    ///         against the full schema after the deterministic repairs (JSON extraction from prose,
    ///         mechanical repair of naked quotes, trailing commas and unclosed brackets, repeated
    ///         keys), and (3) when the answer still does not parse or violates the schema, runs at
    ///         most <see cref="MaxJsonRepairAttempts" /> repair calls that send only the broken answer,
    ///         the errors and the schema back — never the original prompt or context. If the answer
    ///         is still invalid the node fails with an error that names the violated path(s);
    ///         <see cref="ContinueOnError" /> applies as usual.
    ///     </para>
    ///     <para>
    ///         Schema keywords the API does not support for constrained decoding (numeric and string
    ///         length constraints, <c>pattern</c>, array size constraints) are removed from the copy
    ///         sent to the API and enforced by the client-side validation only.
    ///     </para>
    ///     <para>
    ///         Without <c>jsonSchema</c> the node behaves exactly as before: no constrained decoding,
    ///         no validation, no repair calls.
    ///     </para>
    /// </remarks>
    [PropertyGroup("Output", 4, "code")]
    public string? JsonSchema { get; set; }

    /// <summary>
    ///     Upper bound of repair calls when a <c>jsonSchema</c> answer does not parse or does not
    ///     validate (default 1, hard-capped at 2, 0 = no repair call). Each call resends only the
    ///     broken answer, the parser or validation errors and the schema. Ignored without
    ///     <c>jsonSchema</c>.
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
    ///     Optional JSONPath where the node writes what its API calls used (AB#8658): <c>model</c>,
    ///     <c>calls</c>, <c>inputTokens</c>, <c>outputTokens</c>, <c>cacheReadInputTokens</c>,
    ///     <c>cacheCreationInputTokens</c> and <c>estimatedCostUsd</c> (with <c>priceListDate</c>), summed
    ///     over every call of the execution — tool rounds and JSON repair calls included. Not set = nothing
    ///     is written (the behaviour before AB#8658).
    /// </summary>
    /// <remarks>
    ///     <c>inputTokens</c> is the uncached remainder; the full prompt size is the sum of the three input
    ///     fields. <c>estimatedCostUsd</c> uses the adapter's built-in Anthropic list prices
    ///     (first-party API, 5-minute cache writes) and is <c>null</c> for a model the table does not know.
    ///     It is an estimate, not the invoice. With <c>continueOnError</c> the usage is written for a failed
    ///     query too, since the calls were made and paid.
    /// </remarks>
    [PropertyGroup("Output", 6, "jsonpath")]
    public string? UsageOutputPath { get; set; }

    /// <summary>
    ///     When <c>true</c>, the main content of the user message (the value at <c>path</c>) is sent as its
    ///     own text block with an <c>ephemeral</c> prompt-cache breakpoint, followed by a second block with
    ///     the <c>dataPaths</c> context, the caller and the question (AB#8658). Calls whose request is
    ///     identical up to the end of that block (same tools, same system prompt, same source) read it from
    ///     the cache (<c>cacheReadInputTokens</c>) within its 5-minute lifetime: every MCP tool round of one
    ///     execution, and repeated runs of the same node over the same source (e.g. reviewer rounds that only
    ///     change the draft in <c>dataPaths</c>). Default <c>false</c>: the user message is a single string,
    ///     as before; the text the model reads is the same either way.
    /// </summary>
    /// <remarks>
    ///     A cache write costs 1.25× input once; a hit costs about 0.1× (less on newer models). It pays off
    ///     from the second call over the same source. Prefixes below the model's minimum cacheable length
    ///     (512–4096 tokens) are silently not cached. The cache is a prefix match (tools, then system prompt,
    ///     then messages): two nodes with different system prompts never share the cached source. The system
    ///     prompt and the tool list are cached regardless of this setting.
    /// </remarks>
    [PropertyGroup("AI Configuration", 7)]
    public bool CacheSource { get; set; }
}