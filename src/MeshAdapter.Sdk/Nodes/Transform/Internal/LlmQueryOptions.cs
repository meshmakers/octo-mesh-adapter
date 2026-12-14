using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     What one LLM query node asks of the <see cref="LlmQueryEngine" />: the values of the node's
///     configuration, mapped by the node, and the few texts that differ per node. The engine reads no
///     node configuration type, so every node that maps to this record runs the same code.
/// </summary>
internal sealed record LlmQueryOptions
{
    /// <summary>The node as pipeline authors write it (e.g. <c>AnthropicAiQuery@1</c>); part of warnings.</summary>
    public required string NodeDisplayName { get; init; }

    /// <summary>The <c>clientInfo.name</c> the node announces in the MCP <c>initialize</c> request.</summary>
    public required string McpClientName { get; init; }

    /// <summary>The system prompt of a node that sets none and uses no prompt template.</summary>
    public required string DefaultSystemPrompt { get; init; }

    /// <summary>JSON path of the main content.</summary>
    public string Path { get; init; } = "$";

    /// <summary>JSON path the processed answer is written to.</summary>
    public string TargetPath { get; init; } = "$";

    /// <summary>How the answer is written to <see cref="TargetPath" />.</summary>
    public TargetValueWriteModes TargetValueWriteMode { get; init; } = TargetValueWriteModes.Overwrite;

    /// <summary>The value kind the answer is written as.</summary>
    public ValueKinds TargetValueKind { get; init; } = ValueKinds.Simple;

    /// <summary>Whether the answer extends or replaces the document.</summary>
    public DocumentModes DocumentMode { get; init; } = DocumentModes.Extend;

    /// <summary>Name of the AiConfiguration that holds the API key and, optionally, model, limits and MCP URL.</summary>
    public string? ApiKeyConfigurationName { get; init; }

    /// <summary>API key set on the node itself; used when the AiConfiguration yields none.</summary>
    public string? ApiKey { get; init; }

    /// <summary>
    ///     Model set on the node. With <see cref="PipelineModelFirst" /> it wins over the prompt template and the
    ///     AiConfiguration; otherwise both win over it.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    ///     Whether the model the pipeline names wins: node <see cref="Model" />, then the prompt template's model, then
    ///     the AiConfiguration's <c>aiModel</c> as the default (<c>LlmQuery@1</c>). <c>false</c> keeps the order of
    ///     <c>AnthropicAiQuery@1</c>: template, AiConfiguration, node.
    /// </summary>
    public bool PipelineModelFirst { get; init; }

    /// <summary>Name of the AiPromptTemplate that supplies prompt, model and limits.</summary>
    public string? PromptTemplateName { get; init; }

    /// <summary>The question; wins over the template's user template.</summary>
    public string? Question { get; init; }

    /// <summary>JSON paths whose values are added to the prompt as additional context.</summary>
    public string[]? DataPaths { get; init; }

    /// <summary>JSON paths whose base64 values are sent as image or PDF attachments; none when empty.</summary>
    public string[]? AttachmentPaths { get; init; }

    /// <summary>The most attachments one query may send.</summary>
    public int MaxAttachments { get; init; } = LlmAttachmentDefaults.MaxAttachments;

    /// <summary>The largest single attachment in decoded bytes.</summary>
    public int MaxAttachmentBytes { get; init; } = LlmAttachmentDefaults.MaxAttachmentBytes;

    /// <summary>The sum of all attachments in decoded bytes.</summary>
    public int MaxTotalAttachmentBytes { get; init; } = LlmAttachmentDefaults.MaxTotalAttachmentBytes;

    /// <summary>The most PDF pages one query may send, all PDF attachments together.</summary>
    public int MaxPdfPages { get; init; } = LlmAttachmentDefaults.MaxPdfPages;

    /// <summary>The long edge an image is downscaled to before it is sent; <c>0</c> or <c>null</c> sends it unchanged.</summary>
    public int? MaxImageDimension { get; init; } = LlmAttachmentDefaults.MaxImageDimension;

    /// <summary>The JPEG quality (1-100) of a downscaled image.</summary>
    public int ImageJpegQuality { get; init; } = LlmAttachmentDefaults.ImageJpegQuality;

    /// <summary>
    ///     Whether the provider may get PDF documents. <c>false</c> (an OpenAI-compatible endpoint without the node
    ///     option <c>allowPdfAttachments</c>) fails a PDF attachment before the call instead of dropping it.
    /// </summary>
    public bool SupportsPdfAttachments { get; init; } = true;

    /// <summary>System prompt set on the node; an empty one sends no system prompt.</summary>
    public string? SystemPrompt { get; init; }

    /// <summary>Output-token limit set on the node.</summary>
    public int MaxTokens { get; init; }

    /// <summary>Temperature set on the node; <c>null</c> sends none unless a template or AiConfiguration sets one.</summary>
    public double? Temperature { get; init; }

    /// <summary>
    ///     Highest AiConfiguration temperature the run takes (default 1.0, the Anthropic range). <c>LlmQuery@1</c> sets
    ///     2.0, the OpenAI-compatible range; the provider refuses what it does not accept.
    /// </summary>
    public double MaxTemperature { get; init; } = 1.0;

    /// <summary><c>json</c> or <c>text</c>.</summary>
    public string ResponseFormat { get; init; } = "json";

    /// <summary>Whether the unprocessed answer is written as well.</summary>
    public bool IncludeRawResponse { get; init; }

    /// <summary>JSON path of the unprocessed answer.</summary>
    public string? RawResponseOutputPath { get; init; }

    /// <summary>
    ///     Whether the node has an inline <c>apiKey</c> option. A node without one is pointed to the AiConfiguration
    ///     when no key is found.
    /// </summary>
    public bool HasInlineApiKeyOption { get; init; } = true;

    /// <summary>
    ///     Whether the node can leave the temperature unset. The warning about a refused temperature then advises to
    ///     remove it from the node; otherwise it advises a node where the temperature is optional.
    /// </summary>
    public bool TemperatureIsOptional { get; init; }

    /// <summary>
    ///     The node's provider option as text (<c>LlmQuery@1</c>); its failure messages then name the model and the
    ///     provider. <c>null</c> keeps the Claude wording of <c>AnthropicAiQuery@1</c>.
    /// </summary>
    public string? ProviderName { get; init; }

    /// <summary>Whether a failed query is logged and the pipeline continues.</summary>
    public bool ContinueOnError { get; init; }

    /// <summary>
    ///     The McpConfigurations whose servers the node uses. When set, server, identity and allowed tools come from
    ///     them and <see cref="McpServerUrl" />, the AiConfiguration's URL and <see cref="McpServiceAccountConfigName" />
    ///     are not used.
    /// </summary>
    public string[]? McpConfigurationNames { get; init; }

    /// <summary>MCP server URL set on the node; the AiConfiguration's URL wins over it.</summary>
    public string? McpServerUrl { get; init; }

    /// <summary>How many tool rounds the model may take.</summary>
    public int MaxToolRounds { get; init; }

    /// <summary>The MCP tools the model may see; all of the server when empty.</summary>
    public string[]? McpToolNames { get; init; }

    /// <summary>Name of the ServiceAccountConfiguration the MCP calls authenticate with.</summary>
    public string? McpServiceAccountConfigName { get; init; }

    /// <summary>The node's own delegation flag; one of the settings that promise tools to the model.</summary>
    public bool McpDelegateToCaller { get; init; }

    /// <summary>Whether the MCP calls run on the caller's identity, whichever spelling the node used.</summary>
    public bool DelegatesToCaller { get; init; }

    /// <summary>JSON path of the earlier turns of the conversation.</summary>
    public string? ConversationHistoryPath { get; init; }

    /// <summary>The JSON sample shown to the model when no schema is set.</summary>
    public string JsonFormatSample { get; init; } = string.Empty;

    /// <summary>The JSON Schema of the answer (guaranteed JSON).</summary>
    public string? JsonSchema { get; init; }

    /// <summary>How many repair calls may follow an answer that violates the schema.</summary>
    public int MaxJsonRepairAttempts { get; init; }

    /// <summary>
    ///     Who enforces <see cref="JsonSchema" />: <see cref="LlmSchemaEnforcement.Provider" /> (default)
    ///     sends it for constrained decoding, <see cref="LlmSchemaEnforcement.ValidateOnly" /> sends no response
    ///     format and validates client-side only.
    /// </summary>
    public string SchemaEnforcement { get; init; } = LlmSchemaEnforcement.Provider;

    /// <summary>
    ///     Whether the chat client of the run speaks the Anthropic Messages API. Only then a schema over
    ///     the API's documented limits (<see cref="AnthropicSchemaLimits" />) runs validate-only by itself.
    /// </summary>
    public bool UsesAnthropicMessagesApi { get; init; }

    /// <summary>JSON path the token usage is written to.</summary>
    public string? UsageOutputPath { get; init; }

    /// <summary>Whether the main content carries a prompt-cache breakpoint.</summary>
    public bool CacheSource { get; init; }

    /// <summary>
    ///     The longest tool result, in UTF-16 code units, that enters the conversation uncut.
    /// </summary>
    public int MaxToolResultChars { get; init; } = LlmQueryEngine.DefaultMaxToolResultChars;

    /// <summary>
    ///     Whether the node resolved a sealed provider endpoint (endpoint and key configured together). Then
    ///     <see cref="SealedProviderApiKey" /> is the key of the run and the AiConfiguration's <c>apiKey</c> and
    ///     <see cref="ApiKey" /> are never used, not even when the sealed endpoint has no key.
    /// </summary>
    public bool HasSealedProviderEndpoint { get; init; }

    /// <summary>The key of the sealed endpoint; <c>null</c> for a keyless one (no key header is sent).</summary>
    public string? SealedProviderApiKey { get; init; }

    /// <summary>
    ///     Whether the node resolved the plain <c>baseUrl</c> of the AiConfiguration (and no sealed endpoint). The
    ///     AiConfiguration's <c>apiKey</c> goes to that URL; without one the run is keyless (no key header is sent),
    ///     e.g. for a local Ollama.
    /// </summary>
    public bool HasConfiguredBaseUrl { get; init; }

    /// <summary>
    ///     The pipeline service account's token for the central-key LLM gateway (AB#8691), set when the node runs
    ///     with the central key. It is then the credential of every call of the run (tool rounds and JSON repair
    ///     calls included), sent as a bearer token to the gateway; no API key of the AiConfiguration or the node is
    ///     read. Registered as a secret of the execution like any key.
    /// </summary>
    public string? CentralGatewayToken { get; init; }
}
