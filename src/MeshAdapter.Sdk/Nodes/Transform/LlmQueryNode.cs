using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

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
    IServiceAccountTokenService serviceAccountTokenService,
    IOptions<MeshAdapterConfiguration>? meshAdapterConfiguration = null)
    : IPipelineNode
{
    /// <summary>The node as pipeline authors write it; part of the node's warnings.</summary>
    internal const string NodeDisplayName = "LlmQuery@1";

    /// <summary>The client name the node announces to the MCP server.</summary>
    internal const string McpClientName = "OctoMesh-LlmQueryNode";

    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var config = nodeContext.GetNodeConfiguration<LlmQueryNodeConfiguration>();
        if (config.KeySource == LlmKeySource.Central)
        {
            await RunCentralAsync(config, dataContext, nodeContext);
            return;
        }

        // Before any request: an endpoint that is not valid fails the node, whatever continueOnError says.
        // Precedence: the sealed providerEndpoint (legacy) > baseUrl + apiKey > apiKey alone (provider default).
        var sealedEndpoint = ResolveProviderEndpoint(config, etlContext, nodeContext);
        var configuredBaseUrl = ResolveBaseUrl(config, sealedEndpoint, etlContext, nodeContext);
        var baseUrl = sealedEndpoint?.BaseUrl ?? configuredBaseUrl;
        RequireEndpointOfProvider(config, baseUrl, nodeContext);
        var engine = new LlmQueryEngine(etlContext, httpClientFactory, serviceAccountTokenService,
            CreateChatClientFactory(config, httpClientFactory, baseUrl),
            McpServerAllowList.Parse(meshAdapterConfiguration?.Value.McpServerAllowList));
        await engine.RunAsync(ToOptions(config, sealedEndpoint, configuredBaseUrl), dataContext, nodeContext, next);
    }

    /// <summary>
    ///     <c>keySource: Central</c>: the central Meshmakers key through the AI service's LLM gateway. The only
    ///     credential of the run is the pipeline service account's gateway token, sent as bearer to the gateway; no
    ///     key of the AiConfiguration is read for sending and the Configured path is never taken. A configuration that
    ///     cannot run this way (<see cref="ResolveCentralGateway" />) or a missing token fails before any model request and
    ///     honours <c>continueOnError</c> like the engine's configuration errors: logged and the data passed on, or
    ///     the node fails.
    /// </summary>
    private async Task RunCentralAsync(LlmQueryNodeConfiguration config, IDataContext dataContext,
        INodeContext nodeContext)
    {
        LlmGatewayAccess gateway;
        string token;
        try
        {
            gateway = ResolveCentralGateway(config, meshAdapterConfiguration?.Value, etlContext, nodeContext);
            token = await etlContext.GetLlmGatewayTokenAsync() ?? string.Empty;
            if (token.Length == 0)
            {
                throw new InvalidOperationException(
                    $"[{nodeContext.NodePath}]: {NodeDisplayName} with keySource Central needs a token of the " +
                    "pipeline's service account for the AI service's LLM gateway (scope ai.llm.invoke), and none " +
                    "could be acquired. The pipeline needs a service account that is allowed the scope; see the " +
                    "adapter log for the cause. No request was sent.");
            }
        }
        catch (InvalidOperationException ex) when (config.ContinueOnError)
        {
            nodeContext.Error($"Error during AI query: {ex.Message}");
            await next(dataContext, nodeContext);
            return;
        }

        nodeContext.RegisterSecret(token);
        nodeContext.Info($"Using the central Meshmakers key through the AI service's LLM gateway ({gateway.BaseUrl})");
        var engine = new LlmQueryEngine(etlContext, httpClientFactory, serviceAccountTokenService,
            credential => new AnthropicMessagesChatClient(httpClientFactory, credential, gateway: gateway,
                gatewayBearer: _ => CurrentGatewayTokenAsync(nodeContext)),
            McpServerAllowList.Parse(meshAdapterConfiguration?.Value.McpServerAllowList));
        await engine.RunAsync(ToOptions(config) with { CentralGatewayToken = token }, dataContext, nodeContext,
            next);
    }

    /// <summary>
    ///     The gateway token for one model call, fetched right before it is sent: the token service hands out a cached
    ///     token while it is valid and a new one after, so a run whose tool rounds outlast a token never sends an
    ///     expired one. Every token is registered as a secret before it is used.
    /// </summary>
    /// <exception cref="InvalidOperationException">No token could be acquired; this model call is not sent.</exception>
    private async ValueTask<string> CurrentGatewayTokenAsync(INodeContext nodeContext)
    {
        var current = await etlContext.GetLlmGatewayTokenAsync();
        if (string.IsNullOrEmpty(current))
        {
            throw new InvalidOperationException(
                $"[{nodeContext.NodePath}]: {NodeDisplayName} with keySource Central could not acquire a new token of " +
                "the pipeline's service account for the AI service's LLM gateway (scope ai.llm.invoke) during the " +
                "run; see the adapter log for the cause. The model call was not sent.");
        }

        nodeContext.RegisterSecret(current);
        return current;
    }

    /// <summary>
    ///     The gateway of a node with <c>keySource: Central</c>, after the checks that keep a tenant key off the
    ///     central path: the provider must be <see cref="LlmProvider.Anthropic" /> (the gateway speaks the Messages
    ///     API only); the AiConfiguration named by <c>apiKeyConfigurationName</c> must not set <c>apiKey</c>,
    ///     <c>baseUrl</c> or <c>providerEndpoint</c> (a key or endpoint that would be silently ignored); and the
    ///     adapter's <c>LlmGatewayUrl</c> must be usable. The messages name the attributes, never their values.
    /// </summary>
    /// <exception cref="InvalidOperationException">The configuration cannot run on the central key; nothing has been sent.</exception>
    internal static LlmGatewayAccess ResolveCentralGateway(LlmQueryNodeConfiguration config,
        MeshAdapterConfiguration? adapterConfiguration, IMeshEtlContext etlContext, INodeContext nodeContext)
    {
        if (config.Provider != LlmProvider.Anthropic)
        {
            throw new InvalidOperationException(
                $"[{nodeContext.NodePath}]: {NodeDisplayName} with keySource Central works only with provider " +
                $"{LlmProvider.Anthropic}, not {config.Provider}: the AI service's LLM gateway serves the Anthropic " +
                "Messages API only. No request was sent.");
        }

        var conflicts = CentralConflictProperties
            .Where(property => IsSet(property, LlmQueryEngine.ReadAiConfigurationProperty(
                config.ApiKeyConfigurationName, property, etlContext, nodeContext)))
            .ToList();
        if (conflicts.Count > 0)
        {
            throw new InvalidOperationException(
                $"[{nodeContext.NodePath}]: {NodeDisplayName} with keySource Central cannot use AiConfiguration " +
                $"'{config.ApiKeyConfigurationName}': it sets {string.Join(", ", conflicts)}. The central key is " +
                "held by the AI service and no key or endpoint may be configured for the node. Clear " +
                $"{string.Join(", ", conflicts)} there, or name an AiConfiguration without them. No request was sent.");
        }

        return LlmGatewayAccess.TryCreate(adapterConfiguration?.LlmGatewayUrl,
                   etlContext.PipelineRtEntityId.RtId.ToString(), etlContext.PipelineExecutionId) ??
               throw new InvalidOperationException(
                   $"[{nodeContext.NodePath}]: {NodeDisplayName} with keySource Central needs the AI service's LLM " +
                   "gateway, but this adapter has no valid 'Adapter:LlmGatewayUrl' (OCTO_ADAPTER__LLMGATEWAYURL). " +
                   "No request was sent.");
    }

    /// <summary>The AiConfiguration attributes a node with <c>keySource: Central</c> refuses.</summary>
    internal static readonly string[] CentralConflictProperties =
        ["apiKey", BaseUrlProperty, LlmProviderEndpoint.Property];

    /// <summary>
    ///     Whether an AiConfiguration attribute counts as set for the Central conflict check. The sealed
    ///     providerEndpoint keeps the unset rule of its own reader (absent, null or empty text): whitespace there is a
    ///     set, malformed endpoint and so a conflict. For apiKey and baseUrl whitespace counts as unset.
    /// </summary>
    private static bool IsSet(string property, System.Text.Json.Nodes.JsonNode? value)
    {
        return value switch
        {
            null => false,
            System.Text.Json.Nodes.JsonValue text when text.TryGetValue<string>(out var s) =>
                property == LlmProviderEndpoint.Property ? s.Length > 0 : !string.IsNullOrWhiteSpace(s),
            _ => true
        };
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
            // The pipeline's model wins over the AiConfiguration's aiModel, which stays the default.
            PipelineModelFirst = true,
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
            // An OpenAI-compatible endpoint gets a PDF only when the node allows it (not every endpoint reads
            // PDF files); otherwise a PDF fails before the call. Anthropic always takes PDFs.
            SupportsPdfAttachments = config.Provider == LlmProvider.Anthropic || config.AllowPdfAttachments,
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
            SchemaEnforcement = config.SchemaEnforcement,
            // Provider Anthropic speaks the Messages API at every endpoint (public API, baseUrl, central gateway).
            UsesAnthropicMessagesApi = config.Provider == LlmProvider.Anthropic,
            UsageOutputPath = config.UsageOutputPath,
            CacheSource = config.CacheSource,
            MaxToolResultChars = config.MaxToolResultChars ?? LlmQueryNodeConfiguration.DefaultMaxToolResultChars,
            HasSealedProviderEndpoint = endpoint != null,
            SealedProviderApiKey = endpoint?.ApiKey,
            HasConfiguredBaseUrl = endpoint == null && configuredBaseUrl != null
        };
    }
}
