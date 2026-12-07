using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.AI;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

/// <summary>
///     <c>LlmQuery@1</c>: the provider-agnostic LLM query node, a thin shim over the shared
///     <see cref="LlmQueryEngine" /> like <c>AnthropicAiQuery@1</c>. The node maps its configuration to
///     <see cref="LlmQueryOptions" /> and supplies the chat client of the configured provider at the
///     configured base URL; prompt, MCP, tool loop, answer and usage are the engine's.
/// </summary>
/// <remarks>
///     The node and its configuration are lifted from the LlmQuery prototype by Philipp Schwaab; the
///     prototype's own query code is replaced by the engine.
/// </remarks>
[NodeConfiguration(typeof(LlmQueryNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class LlmQueryNode(
    NodeDelegate next,
    IMeshEtlContext etlContext,
    IHttpClientFactory httpClientFactory,
    IServiceAccountTokenService serviceAccountTokenService)
    : IPipelineNode
{
    /// <summary>The node as pipeline authors write it; part of the node's warnings.</summary>
    internal const string NodeDisplayName = "LlmQuery@1";

    /// <summary>The client name the node announces to the MCP server.</summary>
    internal const string McpClientName = "OctoMesh-LlmQueryNode";

    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var config = nodeContext.GetNodeConfiguration<LlmQueryNodeConfiguration>();
        // Before any request: an endpoint that is not valid fails the node, whatever continueOnError says.
        // Precedence: the sealed providerEndpoint (legacy) > baseUrl + apiKey > apiKey alone (provider default).
        var sealedEndpoint = ResolveProviderEndpoint(config, etlContext, nodeContext);
        var configuredBaseUrl = ResolveBaseUrl(config, sealedEndpoint, etlContext, nodeContext);
        var baseUrl = sealedEndpoint?.BaseUrl ?? configuredBaseUrl;
        RequireEndpointOfProvider(config, baseUrl, nodeContext);
        var engine = new LlmQueryEngine(etlContext, httpClientFactory, serviceAccountTokenService,
            CreateChatClientFactory(config, httpClientFactory, baseUrl));
        await engine.RunAsync(ToOptions(config, sealedEndpoint, configuredBaseUrl), dataContext, nodeContext, next);
    }

    /// <summary>
    ///     The chat client of the configured provider at the resolved base URL, for an API key. At a configured
    ///     endpoint a provider error that says the API is not there (HTTP 404/405) names the node option
    ///     <c>provider</c> and the endpoint's host (<see cref="LlmProviderMismatchChatClient" />).
    /// </summary>
    internal static Func<string, IChatClient> CreateChatClientFactory(LlmQueryNodeConfiguration config,
        IHttpClientFactory httpClientFactory, Uri? baseUrl)
    {
        Func<string, IChatClient> create = config.Provider switch
        {
            LlmProvider.Anthropic => apiKey => new AnthropicMessagesChatClient(httpClientFactory, apiKey, baseUrl),
            LlmProvider.OpenAiCompatible when baseUrl != null => apiKey =>
                new OpenAiCompatibleChatClient(httpClientFactory, apiKey, baseUrl),
            _ => throw new NotSupportedException($"Provider '{config.Provider}' is not supported.")
        };
        return baseUrl == null
            ? create
            : apiKey => new LlmProviderMismatchChatClient(create(apiKey), config.Provider, baseUrl);
    }

    /// <summary>The plain endpoint of the AiConfiguration (the form's "Endpoint URL") in its payload.</summary>
    internal const string BaseUrlProperty = "baseUrl";

    /// <summary>
    ///     The plain <c>baseUrl</c> of the AiConfiguration named by <c>apiKeyConfigurationName</c>, or <c>null</c>
    ///     when none is set or the sealed <c>providerEndpoint</c> wins. With both set, one warning names both
    ///     attributes and the one that won; no value is logged but the URL itself. The configuration's
    ///     <c>apiKey</c> is sent to this URL; without one no key header is sent (a local model).
    /// </summary>
    /// <exception cref="InvalidOperationException">The URL breaks the rule of <see cref="LlmBaseUrl" />; nothing has been sent.</exception>
    internal static Uri? ResolveBaseUrl(LlmQueryNodeConfiguration config, LlmProviderEndpoint? sealedEndpoint,
        IMeshEtlContext etlContext, INodeContext nodeContext)
    {
        var text = LlmQueryEngine.ReadAiConfigurationString(config.ApiKeyConfigurationName, BaseUrlProperty,
            etlContext, nodeContext);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (sealedEndpoint != null)
        {
            nodeContext.Warning(
                $"[{nodeContext.NodePath}]: AiConfiguration '{config.ApiKeyConfigurationName}' sets both " +
                $"{LlmProviderEndpoint.Property} and {BaseUrlProperty}: {LlmProviderEndpoint.Property} wins with its own " +
                $"key, {BaseUrlProperty} is ignored. Clear one of them.");
            return null;
        }

        // The rule only, never the value: a key pasted into the Endpoint URL is not registered as a secret.
        if (!LlmBaseUrl.TryParse(text, out var baseUrl, out var rule))
        {
            throw new InvalidOperationException(
                $"[{nodeContext.NodePath}]: The {BaseUrlProperty} (Endpoint URL) of AiConfiguration " +
                $"'{config.ApiKeyConfigurationName}' is not valid: {rule}. No request was sent.");
        }

        nodeContext.Info(
            $"Provider endpoint {baseUrl!.AbsoluteUri.TrimEnd('/')} from the {BaseUrlProperty} of AiConfiguration " +
            $"'{config.ApiKeyConfigurationName}'");
        return baseUrl;
    }

    /// <summary>
    ///     The one place that decides where the provider is reached: the sealed <c>providerEndpoint</c> of the
    ///     AiConfiguration named by <c>apiKeyConfigurationName</c> (<see cref="LlmProviderEndpoint" />: the endpoint
    ///     and its own key, set together), or <c>null</c> for the provider's public endpoint with the
    ///     configuration's <c>apiKey</c>. The endpoint URL is logged; its key never.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is set and not valid; nothing has been sent.</exception>
    internal static LlmProviderEndpoint? ResolveProviderEndpoint(LlmQueryNodeConfiguration config,
        IMeshEtlContext etlContext, INodeContext nodeContext)
    {
        var endpoint = LlmProviderEndpoint.Resolve(config.ApiKeyConfigurationName, etlContext, nodeContext);
        if (endpoint != null)
        {
            nodeContext.Info(
                $"Provider endpoint {endpoint.BaseUrl.AbsoluteUri.TrimEnd('/')} from the providerEndpoint of AiConfiguration " +
                $"'{config.ApiKeyConfigurationName}'" + (endpoint.ApiKey == null ? " (no key)" : string.Empty));
        }

        return endpoint;
    }

    /// <summary>
    ///     A provider without a public default endpoint needs a configured one: <c>OpenAiCompatible</c> without a
    ///     <c>baseUrl</c> (the form's "Endpoint URL") or a <c>providerEndpoint</c> fails the node before any request,
    ///     whatever <c>continueOnError</c> says, so the <c>apiKey</c> of the AiConfiguration never goes to an
    ///     endpoint nobody configured.
    /// </summary>
    /// <exception cref="InvalidOperationException">The provider needs an endpoint and none is set.</exception>
    internal static void RequireEndpointOfProvider(LlmQueryNodeConfiguration config, Uri? baseUrl,
        INodeContext nodeContext)
    {
        if (config.Provider == LlmProvider.OpenAiCompatible && baseUrl == null)
        {
            throw new InvalidOperationException(
                $"[{nodeContext.NodePath}]: {NodeDisplayName} with provider {LlmProvider.OpenAiCompatible} needs an " +
                $"endpoint: set the Endpoint URL ({BaseUrlProperty}) of AiConfiguration " +
                $"'{config.ApiKeyConfigurationName}' (the legacy {LlmProviderEndpoint.Property} works too). " +
                "No request was sent.");
        }
    }

    /// <summary>
    ///     The node's configuration as the engine reads it. With a sealed endpoint the engine uses that endpoint's
    ///     key (none for a keyless one) and never the <c>apiKey</c> of the AiConfiguration. With a configured
    ///     <c>baseUrl</c> the engine sends the AiConfiguration's <c>apiKey</c> there, or no key when it has none.
    /// </summary>
    internal static LlmQueryOptions ToOptions(LlmQueryNodeConfiguration config, LlmProviderEndpoint? endpoint = null,
        Uri? configuredBaseUrl = null)
    {
        var delegatesToCaller = config.Identity == NodeExecutionIdentity.Caller;
        return new LlmQueryOptions
        {
            NodeDisplayName = NodeDisplayName,
            McpClientName = McpClientName,
            DefaultSystemPrompt = LlmQueryNodeConfiguration.DefaultSystemPrompt,
            Path = config.Path,
            TargetPath = config.TargetPath,
            TargetValueWriteMode = config.TargetValueWriteMode,
            TargetValueKind = config.TargetValueKind,
            DocumentMode = config.DocumentMode,
            ApiKeyConfigurationName = config.ApiKeyConfigurationName,
            // No inline key: the key comes from the AiConfiguration only.
            ApiKey = null,
            HasInlineApiKeyOption = false,
            TemperatureIsOptional = true,
            Model = config.Model,
            PromptTemplateName = config.PromptTemplateName,
            Question = config.Question,
            DataPaths = config.DataPaths,
            AttachmentPaths = config.AttachmentPaths,
            MaxAttachments = config.MaxAttachments,
            MaxAttachmentBytes = config.MaxAttachmentBytes,
            MaxTotalAttachmentBytes = config.MaxTotalAttachmentBytes,
            MaxPdfPages = config.MaxPdfPages,
            MaxImageDimension = config.MaxImageDimension,
            ImageJpegQuality = config.ImageJpegQuality,
            // An OpenAI-compatible endpoint gets images only; a PDF fails before the call.
            SupportsPdfAttachments = config.Provider == LlmProvider.Anthropic,
            SystemPrompt = config.SystemPrompt,
            MaxTokens = config.MaxTokens,
            Temperature = config.Temperature,
            MaxTemperature = 2.0,
            ProviderName = config.Provider.ToString(),
            ResponseFormat = config.ResponseFormat,
            IncludeRawResponse = config.IncludeRawResponse,
            RawResponseOutputPath = config.RawResponseOutputPath,
            ContinueOnError = config.ContinueOnError,
            McpConfigurationNames = config.McpConfigurationNames,
            McpServerUrl = config.McpServerUrl,
            MaxToolRounds = config.MaxToolRounds,
            McpToolNames = config.McpToolNames,
            McpServiceAccountConfigName = config.McpServiceAccountConfigName,
            McpDelegateToCaller = delegatesToCaller,
            DelegatesToCaller = delegatesToCaller,
            ConversationHistoryPath = config.ConversationHistoryPath,
            JsonFormatSample = config.JsonFormatSample,
            JsonSchema = config.JsonSchema,
            MaxJsonRepairAttempts = config.MaxJsonRepairAttempts,
            UsageOutputPath = config.UsageOutputPath,
            CacheSource = config.CacheSource,
            MaxToolResultChars = config.MaxToolResultChars ?? LlmQueryNodeConfiguration.DefaultMaxToolResultChars,
            HasSealedProviderEndpoint = endpoint != null,
            SealedProviderApiKey = endpoint?.ApiKey,
            HasConfiguredBaseUrl = endpoint == null && configuredBaseUrl != null
        };
    }
}
