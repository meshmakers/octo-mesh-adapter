using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Configuration;

/// <summary>
///     Takes <see cref="MeshAdapterConfiguration.McpServerAllowList" /> only from the environment variable the adapter
///     chart renders from the communication operator's <c>--set mcpServerAllowList</c>. A value from any other
///     configuration source, such as a file a workload mounts over the adapter's appsettings, is dropped, so only the
///     cluster decides which MCP servers receive the adapter's service-account or delegated tokens.
/// </summary>
internal sealed class McpServerAllowListFromEnvironment(Func<string, string?> readEnvironmentVariable)
    : IPostConfigureOptions<MeshAdapterConfiguration>
{
    public McpServerAllowListFromEnvironment() : this(Environment.GetEnvironmentVariable)
    {
    }

    public void PostConfigure(string? name, MeshAdapterConfiguration options)
    {
        options.McpServerAllowList = readEnvironmentVariable(McpServerAllowList.EnvironmentVariable);
    }
}
