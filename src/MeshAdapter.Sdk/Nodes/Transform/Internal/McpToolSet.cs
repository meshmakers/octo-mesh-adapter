using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The MCP tools one query offers the model, and for each the server it runs on. A tool call is executed only
///     when its name is in this set: what the model may call is exactly what it was offered.
/// </summary>
internal sealed class McpToolSet
{
    /// <summary>The separator between the configuration name and the tool name of a renamed tool.</summary>
    internal const string CollisionSeparator = "__";

    /// <summary>The longest tool name the provider APIs accept.</summary>
    internal const int MaxToolNameLength = 64;

    private static readonly JsonElement EmptyInputSchema =
        JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });

    private readonly Dictionary<string, McpToolRoute> _routes = new(StringComparer.Ordinal);
    private readonly List<AITool> _tools = [];

    /// <summary>The empty set: no tool is offered and every call is refused.</summary>
    internal static McpToolSet Empty => new();

    /// <summary>The declarations offered to the model, in a stable order.</summary>
    internal IReadOnlyList<AITool> Tools => _tools;

    /// <summary>Number of offered tools.</summary>
    internal int Count => _tools.Count;

    /// <summary>The route of an offered tool, by the name the model sees.</summary>
    internal bool TryGetRoute(string exposedName, out McpToolRoute route)
    {
        return _routes.TryGetValue(exposedName, out route!);
    }

    /// <summary>
    ///     The tools of one server, offered under their own names (the path without McpConfiguration). A name the server
    ///     lists twice is offered once.
    /// </summary>
    internal static McpToolSet FromSingleServer(LlmMcpSession session, string endpointUrl, IEnumerable<AITool> tools)
    {
        var set = new McpToolSet();
        foreach (var tool in tools)
        {
            set.TryAdd(tool, tool.Name, new McpToolRoute(session, endpointUrl, tool.Name, null));
        }

        return set;
    }

    /// <summary>
    ///     The tools of several servers. A tool name that only one server offers keeps its name. A name that more
    ///     than one server offers is renamed on every one of them to <c>{configuration}__{tool}</c> (the configuration
    ///     name reduced to letters, digits, <c>_</c> and <c>-</c>), so the model can tell them apart and every call
    ///     reaches the server it was meant for. A renamed name that is too long or still not unique is left out with a
    ///     warning. The servers keep the order in which the node lists them.
    /// </summary>
    internal static McpToolSet FromServers(IReadOnlyList<McpServerTools> servers, Action<string> warn)
    {
        var occurrences = servers
            .SelectMany(server => server.Tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal))
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var set = new McpToolSet();
        foreach (var server in servers)
        {
            foreach (var tool in server.Tools)
            {
                var route = new McpToolRoute(server.Session, server.EndpointUrl, tool.Name, server.ConfigurationName);
                if (!occurrences.Contains(tool.Name))
                {
                    // A name the same server lists twice is offered once; a name another server's prefixed tool
                    // already has is left out with a warning.
                    if (!set.TryAdd(tool, tool.Name, route) &&
                        !ReferenceEquals(set._routes[tool.Name].Session, server.Session))
                    {
                        warn($"MCP tool '{tool.Name}' of McpConfiguration '{server.ConfigurationName}' has the name " +
                             "another server's tool is already offered as; it is left out.");
                    }

                    continue;
                }

                var exposedName = BuildPrefixedName(server.ConfigurationName, tool.Name);
                if (exposedName.Length > MaxToolNameLength)
                {
                    warn($"MCP tool '{tool.Name}' of McpConfiguration '{server.ConfigurationName}' is offered by " +
                         $"several MCP servers and its prefixed name '{exposedName}' is longer than " +
                         $"{MaxToolNameLength} characters; it is left out. Use a shorter configuration name.");
                    continue;
                }

                if (!set.TryAdd(tool, exposedName, route) &&
                    !ReferenceEquals(set._routes[exposedName].Session, server.Session))
                {
                    warn($"MCP tool '{tool.Name}' of McpConfiguration '{server.ConfigurationName}' would be offered as " +
                         $"'{exposedName}', which another tool already has; it is left out.");
                }
            }
        }

        return set;
    }

    /// <summary>The name of a tool that several servers offer: the configuration name, <c>__</c>, the tool name.</summary>
    internal static string BuildPrefixedName(string configurationName, string toolName)
    {
        var prefix = new StringBuilder(configurationName.Length);
        foreach (var c in configurationName)
        {
            prefix.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        }

        return prefix + CollisionSeparator + toolName;
    }

    private bool TryAdd(AITool tool, string exposedName, McpToolRoute route)
    {
        if (!_routes.TryAdd(exposedName, route))
        {
            return false;
        }

        _tools.Add(string.Equals(exposedName, tool.Name, StringComparison.Ordinal) ? tool : Rename(tool, exposedName));
        return true;
    }

    private static AITool Rename(AITool tool, string exposedName)
    {
        return AIFunctionFactory.CreateDeclaration(exposedName, tool.Description,
            tool is AIFunctionDeclaration declaration ? declaration.JsonSchema : EmptyInputSchema);
    }
}

/// <summary>Where an offered tool runs: the MCP session, its server and the tool's name on that server.</summary>
/// <param name="Session">The session (token and MCP session id) of the server.</param>
/// <param name="EndpointUrl">The MCP endpoint URL the calls go to.</param>
/// <param name="ToolName">The name of the tool on the server.</param>
/// <param name="ConfigurationName">The McpConfiguration the server comes from; <c>null</c> on the legacy path.</param>
internal sealed record McpToolRoute(LlmMcpSession Session, string EndpointUrl, string ToolName, string? ConfigurationName);

/// <summary>The effective tools one McpConfiguration contributes, with the session that loaded them.</summary>
/// <param name="ConfigurationName">The well-known name of the McpConfiguration.</param>
/// <param name="Session">The session that loaded the tools and runs their calls.</param>
/// <param name="EndpointUrl">The MCP endpoint URL the calls go to.</param>
/// <param name="Tools">The tools after ceiling and node narrowing.</param>
internal sealed record McpServerTools(
    string ConfigurationName,
    LlmMcpSession Session,
    string EndpointUrl,
    IReadOnlyList<AITool> Tools);
