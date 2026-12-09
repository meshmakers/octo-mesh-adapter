using System.Text.Json;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     One <c>System.Communication/McpConfiguration</c> as a node reads it from the pipeline's configuration: the MCP
///     server, the identity the calls run on and the tools a node may offer at most (the ceiling). The tenant admin
///     writes it; a node can only narrow its tools.
/// </summary>
/// <param name="Name">The well-known name the node referenced.</param>
/// <param name="ServerUrl">The full MCP endpoint URL, used as is.</param>
/// <param name="ServiceAccountConfigurationName">The ServiceAccountConfiguration the calls authenticate with.</param>
/// <param name="AccessToken">
///     A fixed bearer token for the server (Secret). Never part of <see cref="ToString" />; the caller registers it
///     as a secret of the execution before it is used.
/// </param>
/// <param name="AllowCallerDelegation">Whether a node may call the server on behalf of the caller.</param>
/// <param name="AllowAllTools">Every tool of the server is allowed; <paramref name="AllowedToolNames" /> is ignored.</param>
/// <param name="AllowedToolNames">The allowed tools when <paramref name="AllowAllTools" /> is false; empty = none.</param>
internal sealed record McpConfigurationSettings(
    string Name,
    string? ServerUrl,
    string? ServiceAccountConfigurationName,
    string? AccessToken,
    bool AllowCallerDelegation,
    bool AllowAllTools,
    IReadOnlyList<string> AllowedToolNames)
{
    /// <summary>The model of the type, without version.</summary>
    internal const string ModelId = "System.Communication";

    /// <summary>The CK type name.</summary>
    internal const string TypeName = "McpConfiguration";

    /// <summary>Whether the ceiling admits <paramref name="toolName" /> (case-insensitive).</summary>
    internal bool Allows(string toolName)
    {
        return AllowAllTools || AllowedToolNames.Contains(toolName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The configuration without its AccessToken: a record would print every member, the secret too.</summary>
    public override string ToString()
    {
        return $"McpConfiguration {{ Name = {Name}, ServerUrl = {ServerUrl}, " +
               $"ServiceAccountConfigurationName = {ServiceAccountConfigurationName}, " +
               $"HasAccessToken = {!string.IsNullOrEmpty(AccessToken)}, AllowCallerDelegation = {AllowCallerDelegation}, " +
               $"AllowAllTools = {AllowAllTools}, AllowedToolNames = [{string.Join(", ", AllowedToolNames)}] }}";
    }

    /// <summary>
    ///     Registers the AccessToken as a secret and refuses a configuration no call may be made with: both a service
    ///     account and an access token (no silent precedence), or a ServerUrl that breaks the <see cref="LlmBaseUrl" />
    ///     rule (https, plain http only on a loopback address, no user info, query or fragment). The rule applies with
    ///     and without a credential, so a public server is reached over TLS as well. The message names the rule,
    ///     never the value.
    /// </summary>
    /// <exception cref="InvalidOperationException">The configuration is refused; nothing has been sent.</exception>
    internal void EnsureUsable(INodeContext nodeContext)
    {
        var hasAccessToken = !string.IsNullOrEmpty(AccessToken);
        if (hasAccessToken)
        {
            // Masked before anything can log it, also on the error paths below.
            nodeContext.RegisterSecret(AccessToken!);
        }

        if (!string.IsNullOrEmpty(ServiceAccountConfigurationName) && hasAccessToken)
        {
            throw new InvalidOperationException(
                $"McpConfiguration '{Name}' sets both ServiceAccountConfigurationName and AccessToken. Set only one: " +
                "the service account for an OctoMesh MCP server, the access token for a server that needs a bearer " +
                "token, neither for a public server.");
        }

        if (!LlmBaseUrl.TryParse(ServerUrl, "the MCP calls", out _, out var rule))
        {
            throw new InvalidOperationException(
                $"The ServerUrl of McpConfiguration '{Name}' is not allowed: {rule}. No MCP call was made.");
        }
    }

    /// <summary>Whether the ceiling admits no tool at all.</summary>
    internal bool AllowsNoTools => !AllowAllTools && AllowedToolNames.Count == 0;

    /// <summary>The reason for a name the pipeline does not know: no such configuration, or no 'Uses' association.</summary>
    internal static string NotAvailableMessage(string name) =>
        $"McpConfiguration '{name}' is not available to this pipeline. The pipeline needs a 'Uses' " +
        $"association to the {ModelId}/{TypeName} entity with the well-known name '{name}'; a new or " +
        "changed configuration takes effect after the pipeline is redeployed.";

    /// <summary>
    ///     Reads the configuration <paramref name="name" />. Fail-closed: a name the pipeline does not use, a
    ///     configuration of another type (also one whose type is unknown) or a payload that cannot be read yields
    ///     <c>null</c> and the reason in <paramref name="problem" />; the caller then makes no MCP call to it. A
    ///     configuration of another type is refused because only McpConfiguration is protected against writes from
    ///     pipelines: a ceiling read from another type could be widened by the pipeline it limits.
    /// </summary>
    internal static McpConfigurationSettings? TryRead(IGlobalConfiguration globalConfiguration, string name,
        out string? problem)
    {
        problem = null;
        if (!globalConfiguration.IsDefined(name))
        {
            problem = NotAvailableMessage(name);
            return null;
        }

        var typeId = globalConfiguration.GetConfigurationTypeId(name);
        if (typeId == null || typeId.IsEmpty ||
            !string.Equals(typeId.ModelId, ModelId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(typeId.ElementId.Name, TypeName, StringComparison.OrdinalIgnoreCase))
        {
            problem = typeId == null || typeId.IsEmpty
                ? $"Configuration '{name}' has no known type; only a {ModelId}/{TypeName} is accepted."
                : $"Configuration '{name}' is a '{typeId.ModelId}/{typeId.ElementId.Name}', not a {ModelId}/{TypeName}.";
            return null;
        }

        if (ConfigurationSettingsReader.TryGetAttributes(globalConfiguration, name) is not { } attributes)
        {
            problem = $"McpConfiguration '{name}' could not be read (malformed configuration).";
            return null;
        }

        return new McpConfigurationSettings(
            name,
            ConfigurationSettingsReader.ReadString(attributes, "ServerUrl"),
            ConfigurationSettingsReader.ReadString(attributes, "ServiceAccountConfigurationName"),
            ConfigurationSettingsReader.ReadString(attributes, "AccessToken"),
            ReadBoolean(attributes, "AllowCallerDelegation"),
            ReadBoolean(attributes, "AllowAllTools"),
            ReadStringArray(attributes, "AllowedToolNames"));
    }

    /// <summary>
    ///     Case-insensitive read of a Boolean attribute: <c>true</c> only for JSON <c>true</c> or the text
    ///     <c>"true"</c>; absent or anything else is <c>false</c> (the CK default, fail-closed).
    /// </summary>
    internal static bool ReadBoolean(JsonElement attributes, string attributeName)
    {
        return TryGetProperty(attributes, attributeName) is { } value &&
               (value.ValueKind == JsonValueKind.True ||
                (value.ValueKind == JsonValueKind.String &&
                 string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    ///     Case-insensitive read of a string-array attribute: the non-blank strings, trimmed; absent or of another
    ///     shape is empty.
    /// </summary>
    internal static IReadOnlyList<string> ReadStringArray(JsonElement attributes, string attributeName)
    {
        if (TryGetProperty(attributes, attributeName) is not { ValueKind: JsonValueKind.Array } array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim())
            .Where(item => !string.IsNullOrEmpty(item))
            .Select(item => item!)
            .ToList();
    }

    private static JsonElement? TryGetProperty(JsonElement attributes, string attributeName)
    {
        if (attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in attributes.EnumerateObject())
        {
            if (string.Equals(property.Name, attributeName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }
}
