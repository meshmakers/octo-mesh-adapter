using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

/// <summary>
///     <c>McpToolCall@1</c> (AB#8658): one deterministic call of an allowlisted tool on the tenant's MCP
///     service, as a configured service account. See <see cref="McpToolCallNodeConfiguration" />.
/// </summary>
/// <remarks>
///     Order of the checks is part of the contract (tests <c>McpToolCallNodeTests</c>): configuration and
///     allowlist are validated first, then the arguments (plus the execution id, AB#8703), then the service account
///     (it must be linked to the pipeline) and the endpoint (the AiConfiguration's URL, on the adapter's MCP server
///     allow-list) — all before a token is requested or any request is sent. Only the call itself is subject to
///     <c>continueOnError</c>.
/// </remarks>
[NodeConfiguration(typeof(McpToolCallNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class McpToolCallNode(
    NodeDelegate next,
    IMeshEtlContext etlContext,
    IHttpClientFactory httpClientFactory,
    IServiceAccountTokenService serviceAccountTokenService,
    IOptions<MeshAdapterConfiguration> meshAdapterConfiguration)
    : IPipelineNode
{
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var config = nodeContext.GetNodeConfiguration<McpToolCallNodeConfiguration>();

        // Everything up to the URL is deterministic and free: fail before any network call.
        ValidateConfiguration(config, nodeContext);
        var toolName = ResolveToolName(config, dataContext, nodeContext);
        EnsureAllowed(config, toolName, nodeContext);
        var arguments = ResolveArguments(config, dataContext, nodeContext);
        ApplyExecutionId(config, arguments, etlContext.PipelineExecutionId, nodeContext);
        EnsureLinkedServiceAccount(config, etlContext.GlobalConfiguration, nodeContext);
        var allowList = McpServerAllowList.Parse(meshAdapterConfiguration.Value.McpServerAllowList);
        var endpoint = ResolveEndpoint(config, etlContext, allowList, nodeContext);

        string? accessToken = null;
        try
        {
            accessToken = await serviceAccountTokenService.AcquireServiceAccountTokenAsync(
                etlContext.TenantRepository, config.McpServiceAccountConfigName!);
            if (string.IsNullOrEmpty(accessToken))
            {
                // Fail-closed: a write identity is never replaced by "no identity".
                throw new McpToolCallException(
                    $"No access token could be acquired via ServiceAccountConfiguration " +
                    $"'{config.McpServiceAccountConfigName}' (see the adapter log for the reason). The tool " +
                    $"'{toolName}' was not called; MCP calls are never sent unauthenticated.");
            }

            // AB#5538: the token is masked in every diagnostic output of this execution.
            nodeContext.RegisterSecret(accessToken);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(config.TimeoutSeconds));
            var client = new McpToolClient(httpClientFactory.CreateClient(McpToolClient.HttpClientName), endpoint,
                accessToken);

            nodeContext.Debug($"Calling MCP tool '{toolName}' as '{config.McpServiceAccountConfigName}'");
            var result = await client.CallToolAsync(toolName, arguments, timeout.Token);

            dataContext.Set(config.TargetPath, result, config.DocumentMode, config.TargetValueKind,
                config.TargetValueWriteMode);
            nodeContext.Info($"MCP tool '{toolName}' completed");
        }
        catch (Exception ex) when (ex is McpToolCallException or HttpRequestException or OperationCanceledException
                                       or JsonException)
        {
            var message = Redact(ex is OperationCanceledException
                ? $"MCP tool '{toolName}' did not answer within {config.TimeoutSeconds} s."
                : ex.Message, accessToken);
            if (!config.ContinueOnError)
            {
                // The inner exception is dropped on purpose: its message is already redacted into ours,
                // and an HttpRequestException could carry request details.
                throw MeshAdapterPipelineExecutionException.ProcessingError(nodeContext,
                    new McpToolCallException(message));
            }

            nodeContext.Error($"MCP tool call failed: {message}");
        }

        await next(dataContext, nodeContext);
    }

    /// <summary>Configuration errors: never subject to <c>continueOnError</c>.</summary>
    internal static void ValidateConfiguration(McpToolCallNodeConfiguration config, INodeContext nodeContext)
    {
        if (config.AllowedTools is not { Length: > 0 } || config.AllowedTools.Any(string.IsNullOrWhiteSpace))
        {
            throw ConfigurationError(nodeContext,
                "'allowedTools' is required and must list the MCP tool names this node may call.");
        }

        var hasName = !string.IsNullOrWhiteSpace(config.ToolName);
        var hasPath = !string.IsNullOrWhiteSpace(config.ToolNamePath);
        if (hasName == hasPath)
        {
            throw ConfigurationError(nodeContext, "Set exactly one of 'toolName' and 'toolNamePath'.");
        }

        if (!string.IsNullOrWhiteSpace(config.McpServerUrl))
        {
            throw ConfigurationError(nodeContext,
                "'mcpServerUrl' is no longer supported on the node: a service-account token is sent only to the " +
                "McpServerUrl of the AiConfiguration named by 'aiConfigurationName', and only when the adapter's MCP " +
                $"server allow-list ({McpServerAllowList.EnvironmentVariable}, chart value " +
                $"{McpServerAllowList.ChartValue}) contains it. Remove 'mcpServerUrl' and set 'aiConfigurationName'. " +
                "The tool was not called.");
        }

        if (string.IsNullOrWhiteSpace(config.AiConfigurationName))
        {
            throw ConfigurationError(nodeContext,
                "'aiConfigurationName' is required: the MCP server URL comes from the McpServerUrl of that " +
                "AiConfiguration (the pipeline needs a 'Uses' association to it). The tool was not called.");
        }

        if (string.IsNullOrWhiteSpace(config.McpServiceAccountConfigName))
        {
            throw ConfigurationError(nodeContext,
                "'mcpServiceAccountConfigName' is required: the tool call runs as that service account.");
        }

        if (config.TimeoutSeconds <= 0)
        {
            throw ConfigurationError(nodeContext, "'timeoutSeconds' must be positive.");
        }

        if (config.ExecutionIdArgument != null &&
            (string.IsNullOrWhiteSpace(config.ExecutionIdArgument) ||
             config.ExecutionIdArgument.Trim() != config.ExecutionIdArgument))
        {
            throw ConfigurationError(nodeContext,
                "'executionIdArgument' must name a tool argument (no empty name, no leading or trailing spaces).");
        }
    }

    /// <summary>
    ///     AB#8703: writes the id of the current pipeline execution into the argument named by
    ///     <c>executionIdArgument</c> (replacing a value from <c>argumentsPath</c>), so the tool can record the
    ///     exact run. Without an execution id (empty GUID) nothing is written and a warning is logged — a zero id
    ///     would reference no run.
    /// </summary>
    internal static void ApplyExecutionId(McpToolCallNodeConfiguration config, JsonObject arguments,
        Guid pipelineExecutionId, INodeContext nodeContext)
    {
        if (string.IsNullOrEmpty(config.ExecutionIdArgument))
        {
            return;
        }

        if (pipelineExecutionId == Guid.Empty)
        {
            nodeContext.Warning(
                $"No pipeline execution id is available; the argument '{config.ExecutionIdArgument}' is sent unchanged.");
            return;
        }

        arguments[config.ExecutionIdArgument] = pipelineExecutionId.ToString("D");
    }

    internal static string ResolveToolName(McpToolCallNodeConfiguration config, IDataContext dataContext,
        INodeContext nodeContext)
    {
        if (!string.IsNullOrWhiteSpace(config.ToolName))
        {
            return config.ToolName;
        }

        var name = dataContext.GetKind(config.ToolNamePath!) == DataKind.String
            ? dataContext.Get<string>(config.ToolNamePath!)
            : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw ConfigurationError(nodeContext,
                $"'toolNamePath' {config.ToolNamePath} does not resolve to a tool name (string).");
        }

        return name;
    }

    /// <summary>The allowlist check: exact, case-sensitive — MCP tool names are case-sensitive.</summary>
    internal static void EnsureAllowed(McpToolCallNodeConfiguration config, string toolName,
        INodeContext nodeContext)
    {
        if (!config.AllowedTools.Contains(toolName, StringComparer.Ordinal))
        {
            throw ConfigurationError(nodeContext,
                $"MCP tool '{toolName}' is not in this node's allowedTools " +
                $"[{string.Join(", ", config.AllowedTools)}]. The tool was not called.");
        }
    }

    internal static JsonObject ResolveArguments(McpToolCallNodeConfiguration config, IDataContext dataContext,
        INodeContext nodeContext)
    {
        if (string.IsNullOrWhiteSpace(config.ArgumentsPath))
        {
            return new JsonObject();
        }

        if (dataContext.GetKind(config.ArgumentsPath) != DataKind.Object ||
            dataContext.Get<JsonNode>(config.ArgumentsPath) is not JsonObject arguments)
        {
            throw ConfigurationError(nodeContext,
                $"'argumentsPath' {config.ArgumentsPath} does not resolve to a JSON object. The tool was not called.");
        }

        // Detached copy: the request must not hold on to (or mutate) the data context's tree.
        return (JsonObject)arguments.DeepClone();
    }

    /// <summary>
    ///     The service account must be one the pipeline links: a <c>ServiceAccountConfiguration</c> in the
    ///     pipeline's configuration list (its <c>Uses</c> association, or the adapter default the controller hands
    ///     to a pipeline that links none). Any other name is refused before a token is requested.
    /// </summary>
    internal static void EnsureLinkedServiceAccount(McpToolCallNodeConfiguration config,
        IGlobalConfiguration globalConfiguration, INodeContext nodeContext)
    {
        var accountName = config.McpServiceAccountConfigName!;
        if (!globalConfiguration.IsDefined(accountName))
        {
            throw ConfigurationError(nodeContext,
                $"ServiceAccountConfiguration '{accountName}' is not linked to this pipeline. McpToolCall@1 runs " +
                "only as a service account the pipeline uses: add a 'Uses' association from the pipeline to the " +
                $"{ServiceAccountConfigurationTypeName} '{accountName}' (it takes effect after the pipeline is " +
                "redeployed). The tool was not called.");
        }

        if (!IsOfType(globalConfiguration, accountName, ServiceAccountConfigurationTypeName))
        {
            throw ConfigurationError(nodeContext,
                $"Configuration '{accountName}' is not a {ServiceAccountConfigurationTypeName}; " +
                "'mcpServiceAccountConfigName' must name one. The tool was not called.");
        }
    }

    /// <summary>
    ///     The endpoint is the <c>McpServerUrl</c> of the AiConfiguration plus <c>/{tenantId}/mcp</c>. Fail closed:
    ///     no AiConfiguration, no URL, a URL that breaks the https rule or one that is not on the adapter's MCP server
    ///     allow-list stops the node. There is no fallback.
    /// </summary>
    internal static Uri ResolveEndpoint(McpToolCallNodeConfiguration config, IMeshEtlContext etlContext,
        McpServerAllowList allowList, INodeContext nodeContext)
    {
        var configurationName = config.AiConfigurationName!;
        var globalConfiguration = etlContext.GlobalConfiguration;
        if (!globalConfiguration.IsDefined(configurationName))
        {
            throw ConfigurationError(nodeContext,
                $"AiConfiguration '{configurationName}' is not available to this pipeline. The pipeline needs a " +
                $"'Uses' association to the {AiConfigurationTypeName} with that well-known name. The tool was not " +
                "called; there is no fallback URL.");
        }

        if (!IsOfType(globalConfiguration, configurationName, AiConfigurationTypeName))
        {
            throw ConfigurationError(nodeContext,
                $"Configuration '{configurationName}' is not a {AiConfigurationTypeName}; 'aiConfigurationName' " +
                "must name one. The tool was not called.");
        }

        var attributes = ConfigurationSettingsReader.TryGetAttributes(globalConfiguration, configurationName);
        var baseUrl = ConfigurationSettingsReader.ReadString(attributes, "McpServerUrl");
        if (baseUrl == null)
        {
            throw ConfigurationError(nodeContext,
                $"AiConfiguration '{configurationName}' has no McpServerUrl. The tool was not called; there is no " +
                "fallback URL.");
        }

        if (!LlmBaseUrl.TryParse(baseUrl, "the MCP calls", out _, out var rule) ||
            !Uri.TryCreate($"{baseUrl.TrimEnd('/')}/{etlContext.TenantId}/mcp", UriKind.Absolute, out var endpoint))
        {
            throw ConfigurationError(nodeContext,
                $"The McpServerUrl of AiConfiguration '{configurationName}' is not allowed: " +
                $"{rule ?? "it is not an absolute URL"}. The tool was not called.");
        }

        var hostName = endpoint.IsDefaultPort ? endpoint.Host : $"{endpoint.Host}:{endpoint.Port}";
        if (allowList.IgnoredEntryCount > 0)
        {
            nodeContext.Warning(
                $"{allowList.IgnoredEntryCount} entries of the adapter's MCP server allow-list " +
                $"({McpServerAllowList.EnvironmentVariable}) break the URL rule (https, plain http only on a " +
                "loopback address, no user info, query or fragment) and are ignored.");
        }

        if (allowList.IsEmpty)
        {
            throw ConfigurationError(nodeContext,
                $"No MCP server is allowed on this adapter: its MCP server allow-list " +
                $"({McpServerAllowList.EnvironmentVariable}, chart value {McpServerAllowList.ChartValue}) is empty, " +
                $"so no service-account token is sent to host '{hostName}'. Add the installation's MCP service URL " +
                "there. The tool was not called.");
        }

        if (!allowList.Allows(endpoint))
        {
            throw ConfigurationError(nodeContext,
                $"The MCP server host '{hostName}' of AiConfiguration '{configurationName}' is not on this " +
                $"adapter's MCP server allow-list ({McpServerAllowList.EnvironmentVariable}, chart value " +
                $"{McpServerAllowList.ChartValue}). No service-account token is sent to it; add the server there " +
                "only if it is the installation's MCP service. The tool was not called.");
        }

        return endpoint;
    }

    private const string AiConfigurationTypeName = "System.Communication/AiConfiguration";

    private const string ServiceAccountConfigurationTypeName = "System.Communication/ServiceAccountConfiguration";

    private static bool IsOfType(IGlobalConfiguration globalConfiguration, string configurationName,
        string expectedTypeName)
    {
        var typeId = globalConfiguration.GetConfigurationTypeId(configurationName);
        if (typeId == null || typeId.IsEmpty)
        {
            return false;
        }

        var actualTypeName = $"{typeId.ModelId}/{typeId.ElementId.Name}";
        return string.Equals(actualTypeName, expectedTypeName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Defence in depth: the token must never reach a message, even if a server echoed it.</summary>
    internal static string Redact(string message, string? accessToken)
    {
        return string.IsNullOrEmpty(accessToken) ? message : message.Replace(accessToken, "***", StringComparison.Ordinal);
    }

    private static Exception ConfigurationError(INodeContext nodeContext, string reason)
    {
        return MeshAdapterPipelineExecutionException.ProcessingError(nodeContext, new McpToolCallException(reason));
    }
}
