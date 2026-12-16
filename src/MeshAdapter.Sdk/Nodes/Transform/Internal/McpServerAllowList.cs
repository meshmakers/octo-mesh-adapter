using Meshmakers.Octo.MeshAdapter.Nodes.Transform;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The MCP servers a service-account token may be sent to, read from the adapter's own deployment configuration
///     (<c>Adapter:McpServerAllowList</c>), never from tenant data. Empty means no server at all (fail closed).
/// </summary>
internal sealed class McpServerAllowList
{
    internal const string EnvironmentVariable = "OCTO_ADAPTER__MCPSERVERALLOWLIST";

    internal const string ChartValue = "mcpServerAllowList";

    private static readonly char[] EntrySeparators = [',', ';', ' ', '\t', '\r', '\n'];

    private readonly IReadOnlyList<AllowedServer> _allowedServers;

    private McpServerAllowList(IReadOnlyList<AllowedServer> allowedServers, int ignoredEntryCount)
    {
        _allowedServers = allowedServers;
        IgnoredEntryCount = ignoredEntryCount;
    }

    internal bool IsEmpty => _allowedServers.Count == 0;

    internal int EntryCount => _allowedServers.Count;

    internal int IgnoredEntryCount { get; }

    internal static McpServerAllowList Parse(string? configuredValue)
    {
        var allowedServers = new List<AllowedServer>();
        var ignoredEntryCount = 0;
        var entries = (configuredValue ?? string.Empty).Split(EntrySeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var entry in entries)
        {
            if (LlmBaseUrl.TryParse(entry, "the MCP calls", out var entryUri, out _) && entryUri != null)
            {
                allowedServers.Add(AllowedServer.From(entryUri));
            }
            else
            {
                ignoredEntryCount++;
            }
        }

        return new McpServerAllowList(allowedServers, ignoredEntryCount);
    }

    internal bool Allows(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || !string.IsNullOrEmpty(endpoint.UserInfo) || HasAmbiguousPath(endpoint))
        {
            return false;
        }

        return _allowedServers.Any(allowedServer => allowedServer.Matches(endpoint));
    }

    private static readonly string[] AmbiguousPathEscapes = ["%2e", "%2f", "%5c"];

    private static bool HasAmbiguousPath(Uri endpoint)
    {
        var escapedPath = endpoint.AbsolutePath;
        var hasEncodedDotOrSeparator = AmbiguousPathEscapes.Any(escape =>
            escapedPath.Contains(escape, StringComparison.OrdinalIgnoreCase));
        var hasDotSegment = escapedPath.Split('/').Any(segment => segment is "." or "..");
        return hasEncodedDotOrSeparator || hasDotSegment || escapedPath.Contains('\\');
    }

    private sealed record AllowedServer(string Scheme, string Host, int Port, string PathPrefix)
    {
        internal static AllowedServer From(Uri entryUri)
        {
            var pathPrefix = entryUri.AbsolutePath.TrimEnd('/');
            return new AllowedServer(entryUri.Scheme, entryUri.IdnHost, entryUri.Port, pathPrefix);
        }

        internal bool Matches(Uri endpoint)
        {
            var sameServer = string.Equals(endpoint.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(endpoint.IdnHost, Host, StringComparison.OrdinalIgnoreCase) &&
                             endpoint.Port == Port;
            if (!sameServer)
            {
                return false;
            }

            var endpointPath = endpoint.AbsolutePath;
            return PathPrefix.Length == 0 ||
                   string.Equals(endpointPath.TrimEnd('/'), PathPrefix, StringComparison.Ordinal) ||
                   endpointPath.StartsWith(PathPrefix + "/", StringComparison.Ordinal);
        }
    }
}
