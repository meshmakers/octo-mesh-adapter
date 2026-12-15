using System.Text.Json.Nodes;

using HttpMethod = Meshmakers.Octo.MeshAdapter.Nodes.Trigger.HttpMethod;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;

internal class HttpRequestOptions(
    string route,
    HttpMethod method,
    Func<JsonNode, TriggerCallerContext, Task<JsonNode?>> executeFunc,
    bool allowAnonymous,
    string[] requiredRoles,
    bool receivesCredentialHeaders = false,
    bool parsesJsonMediaTypes = false)
{
    public string Route { get; } = route;
    public HttpMethod Method { get; } = method;

    /// <summary>
    /// Invoked with the request body and the caller context. The caller context carries the raw
    /// access token, which is deliberately kept out of the pipeline data — see
    /// <see cref="TriggerCallerContext" />.
    /// </summary>
    public Func<JsonNode, TriggerCallerContext, Task<JsonNode?>> ExecuteFunc { get; } = executeFunc;

    public bool AllowAnonymous { get; } = allowAnonymous;

    public string[] RequiredRoles { get; } = requiredRoles;

    /// <summary>
    /// Independent of <see cref="AllowAnonymous" />: that one decides whether the caller must
    /// authenticate, this one whether the pipeline gets to see the credential.
    /// </summary>
    public bool ReceivesCredentialHeaders { get; } = receivesCredentialHeaders;

    /// <summary>
    /// <c>false</c> (released trigger versions): only a Content-Type of exactly <c>application/json</c>
    /// is parsed; with parameters (<c>; charset=utf-8</c>) or a <c>+json</c> suffix the body arrives as
    /// text. <c>true</c>: the media type is compared without its parameters (RFC 9110, section 8.3.1),
    /// so <c>application/json; charset=utf-8</c> and <c>application/*+json</c> are parsed as well.
    /// </summary>
    public bool ParsesJsonMediaTypes { get; } = parsesJsonMediaTypes;
}