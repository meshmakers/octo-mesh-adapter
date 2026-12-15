using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Sdk.Common.Services;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duende.IdentityModel;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.ServiceClient;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HttpMethod = Meshmakers.Octo.MeshAdapter.Nodes.Trigger.HttpMethod;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;

internal partial class HttpRequestService(
    IOptions<AdapterOptions> adapterOptions,
    IOptions<MeshAdapterConfiguration> meshAdapterConfiguration,
    IAdapterEventService eventService,
    ILogger<HttpRequestService> logger) : IHttpRequestService
{
    private readonly Dictionary<Tuple<string, string>, HttpRequestOptions> _routes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reportedRemovals = new();

    /// <summary>
    /// Withheld from the pipeline data unless the trigger opted in via
    /// <see cref="HttpRequestOptions.ReceivesCredentialHeaders" />, because the data root is echoed
    /// back in the response, persistable by SetPipelineExecutionResult and forwardable by any node.
    /// </summary>
    private static readonly HashSet<string> CredentialHeaders =
        new(StringComparer.OrdinalIgnoreCase) { "Authorization", "Proxy-Authorization", "Cookie" };

    /// <summary>
    /// Claim naming the tenant a user token was issued for. Unprefixed because the JWT options
    /// keep inbound claim types as issued.
    /// </summary>
    private const string TenantIdClaim = "tenant_id";

    /// <summary>
    /// Claim naming the client a token was issued to; the only identity a client-credentials token has.
    /// </summary>
    private const string ClientIdClaim = "client_id";

    /// <summary>
    /// Scope of an agent token (AB#6054). Same value as <c>AgentTokens.AgentScope</c> in octo-common-services, which this
    /// SDK does not reference.
    /// </summary>
    private const string AgentScope = "octo_agent";

    public HttpRouteHandle CreateRoute(HttpRequestOptions options)
    {
        var key = new Tuple<string, string>(options.Method.ToString().ToUpper(), GetUri(options.Route));
        if (!_routes.TryAdd(key, options))
        {
            throw HttpRequestException.RouteAlreadyExists(options.Route);
        }

        return new HttpRouteHandle(this, options);
    }

    public void RemoveRoute(HttpMethod method, string uri)
    {
        var key = new Tuple<string, string>(method.ToString().ToUpper(), GetUri(uri));
        _routes.Remove(key);
    }
    
    public async Task<bool> SendRequestAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        var key = new Tuple<string, string>(context.Request.Method.ToUpper(), path.ToLower());
        if (!_routes.TryGetValue(key, out var route))
        {
            if (_routes.Any(x=> x.Key.Item2 == path.ToLower()))
            {
                return true;
            }
            
            return false;
        }

        if (!await IsCallerAuthorizedAsync(context, route))
        {
            return true;
        }

        JsonObject input = new()
        {
            ["path"] = path.ToLower(),
            ["method"] = route.Method.ToString().ToUpper()
        };

        // The verified caller (AB#4975): a safe subset only — the data root is echoed in the HTTP
        // response and persistable, so no token material may ever travel with it. Exposed to
        // pipeline authors as $.principal (inside ForEach bodies: $.full.principal).
        var callerContext = TriggerCallerContext.Anonymous;
        VerifiedPrincipal? verifiedPrincipal = null;
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var principalRoles = context.User.FindAll(JwtClaimTypes.Role).Select(c => c.Value).ToArray();
            verifiedPrincipal = new VerifiedPrincipal(
                context.User.FindFirstValue(JwtClaimTypes.Subject) ?? context.User.FindFirstValue(ClientIdClaim),
                context.User.FindFirstValue(TenantIdClaim),
                context.User.FindFirstValue(JwtClaimTypes.Email),
                context.User.FindFirstValue(JwtClaimTypes.Name) ??
                context.User.FindFirstValue(JwtClaimTypes.PreferredUserName),
                principalRoles)
            {
                // Names the caller in the engine's write-guard log lines, never the sub; not in $.principal.
                ClientId = RtLoggableCaller.ClientIdFrom(context.User)
            };

            var rolesArray = new JsonArray();
            foreach (var role in principalRoles)
            {
                rolesArray.Add(role);
            }

            input["principal"] = new JsonObject
            {
                ["subjectId"] = verifiedPrincipal.SubjectId,
                ["tenantId"] = verifiedPrincipal.TenantId,
                ["email"] = verifiedPrincipal.Email,
                ["name"] = verifiedPrincipal.Name,
                ["roles"] = rolesArray
            };

            // 🔴 The raw token goes to the trigger's execute delegate ONLY — never into `input`.
            // A node that has to act as the caller against another service (delegation /
            // on-behalf-of, AB#5031) needs the token itself as subject_token, but the data root is
            // echoed back in the response, persistable by SetPipelineExecutionResult@1 and shown in
            // the Studio debug panel. The CredentialHeaders filter below stays exactly as it was.
            callerContext = new TriggerCallerContext(verifiedPrincipal, ExtractBearerToken(context));
        }

        // Expose request headers so trigger nodes can authenticate the caller
        // (e.g. FromTeamsBot validates the Bot Framework JWT in the Authorization
        // header). Existing nodes simply ignore the extra field.
        if (context.Request.Headers.Count > 0)
        {
            var headers = new JsonObject();
            foreach (var (headerKey, headerValue) in context.Request.Headers)
            {
                if (!route.ReceivesCredentialHeaders && CredentialHeaders.Contains(headerKey))
                {
                    continue;
                }

                headers[headerKey] = headerValue.ToString();
            }
            input["headers"] = headers;
        }
        if (context.Request.ContentLength > 0)
        {
            if (context.Request.ContentType == MimeTypes.MimeTypeJson)
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var bodyText = await reader.ReadToEndAsync();
                input["body"] = JsonNode.Parse(bodyText);
            }
            else if (route.ParsesJsonMediaTypes && IsJsonMediaType(context.Request.ContentType))
            {
                // A JSON media type with parameters or a +json suffix. A body that is no valid JSON
                // keeps the shape these requests had before: text with contentType and contentLength.
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var bodyText = await reader.ReadToEndAsync();
                if (TryParseJson(bodyText, out var parsed))
                {
                    input["body"] = parsed;
                }
                else
                {
                    input["body"] = bodyText;
                    input["contentType"] = context.Request.ContentType;
                    input["contentLength"] = context.Request.ContentLength;
                }
            }
            else if (context.Request.ContentType == MimeTypes.MimeText)
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();

                input["body"] = body;
            }
            else if (context.Request.ContentType?.StartsWith("multipart/form-data") == true)
            {
                // Handle multipart/form-data (file uploads)
                var files = new JsonArray();
                var formData = new JsonObject();

                foreach (var file in context.Request.Form.Files)
                {
                    using var memoryStream = new MemoryStream();
                    await file.CopyToAsync(memoryStream);
                    var fileBytes = memoryStream.ToArray();

                    files.Add(new JsonObject
                    {
                        ["fileName"] = file.FileName,
                        ["contentType"] = file.ContentType,
                        ["length"] = file.Length,
                        ["data"] = Convert.ToBase64String(fileBytes),
                        ["encoding"] = "base64"
                    });
                }

                foreach (var (formKey, formValue) in context.Request.Form)
                {
                    if (formValue.Count == 1)
                    {
                        formData[formKey] = formValue[0];
                    }
                    else
                    {
                        var arr = new JsonArray();
                        foreach (var v in formValue)
                        {
                            arr.Add(v);
                        }
                        formData[formKey] = arr;
                    }
                }

                if (files.Count > 0)
                {
                    input["files"] = files;
                }
                if (formData.Count > 0)
                {
                    input["formData"] = formData;
                }
                input["contentType"] = context.Request.ContentType;
            }
            else if (context.Request.ContentLength > 0)
            {
                // Handle binary data and other content types
                using var memoryStream = new MemoryStream();
                await context.Request.Body.CopyToAsync(memoryStream);
                var bytes = memoryStream.ToArray();

                // Check if this might be text-based content
                var contentType = context.Request.ContentType ?? string.Empty;
                if (IsTextBasedContentType(contentType))
                {
                    // Try to decode as UTF-8 text
                    try
                    {
                        var textBody = Encoding.UTF8.GetString(bytes);
                        input["body"] = textBody;
                    }
                    catch
                    {
                        // If UTF-8 decoding fails, treat as binary
                        input["body"] = Convert.ToBase64String(bytes);
                        input["bodyEncoding"] = "base64";
                    }
                }
                else
                {
                    // Binary content - encode as base64
                    input["body"] = Convert.ToBase64String(bytes);
                    input["bodyEncoding"] = "base64";
                }

                input["contentType"] = context.Request.ContentType;
                input["contentLength"] = context.Request.ContentLength;
            }
        }

        if (context.Request.Query.Count > 0)
        {
            var query = new JsonObject();
            foreach (var (queryKey, value) in context.Request.Query)
            {
                if (value.Count == 1)
                {
                    var o = value[0];
                    query[queryKey] = string.IsNullOrWhiteSpace(o) ? null : JsonValue.Create(o);
                    continue;
                }

                var arr = new JsonArray();
                foreach (var v in value)
                {
                    arr.Add(v);
                }
                query[queryKey] = arr;
            }
            input["query"] = query;
        }

        // AB#5674: remember what the request looked like, so a whole copy of it can be recognised
        // in the response even after the pipeline moved it somewhere else.
        var envelope = HttpResponseGuard.RequestEnvelope.Capture(input);

        JsonNode? r;
        try
        {
            r = await route.ExecuteFunc(input, callerContext);
        }
        catch (Exception ex)
        {
            // AB#5370: until here a node that threw answered the caller with a 500 and an EMPTY
            // body — the orchestrator wraps the node's exception in a DataPipelineException, the
            // trigger rethrows everything but a RuntimeRepositoryException, and neither the route
            // middleware nor the host has an exception handler (the developer exception page made
            // it look fine locally). The node's message is the one thing the caller can act on —
            // ListMailFolders@1 words it for the operator — so it becomes the error body.
            var message = ExtractNodeErrorMessage(ex);
            logger.LogPipelineRunFailure(ex, "Route {Method} {Path} failed: {Message}", context.Request.Method, path, message);
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = MimeTypes.MimeTypeJson;
            await context.Response.WriteAsync(new JsonObject { ["errorMessage"] = message }.ToJsonString());
            return true;
        }

        if (r != null)
        {
            LogRemovedOnce(route, HttpResponseGuard.Apply(r, envelope));
            context.Response.ContentType = MimeTypes.MimeTypeJson;
            await context.Response.WriteAsync(r.ToJsonString());
        }
        return true;
    }

    /// <summary>
    /// Reports once per route and removed key set that the response guard had to strip request data
    /// (AB#5674) - the pipeline author should shape the result. Names and locations only, never values.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\[\d+\]")]
    private static partial System.Text.RegularExpressions.Regex ArrayIndex();

    private void LogRemovedOnce(HttpRequestOptions route, List<string> removed)
    {
        if (removed.Count == 0)
        {
            return;
        }

        // Array positions are left out of the key: a route returning a varying number of ForEach
        // items must neither log again nor grow the set of remembered keys per request.
        var keys = string.Join(", ", removed.Select(r => ArrayIndex().Replace(r, "[]")).Distinct().Order());
        if (!_reportedRemovals.TryAdd($"{route.Method} {route.Route}|{keys}", 0))
        {
            return;
        }

        logger.LogWarning(
            "Route {Method} {Route} answered with request data that is never returned to the caller; " +
            "removed from the response: {RemovedKeys}. Shape the result, e.g. with Project@1 clear: true",
            route.Method, route.Route, keys);
    }

    /// <summary>
    ///     The message the route reports for a failed execution (AB#5370): the innermost
    ///     <see cref="PipelineExecutionException" /> in the chain — the node's own words — and,
    ///     when there is none, the outermost message with the orchestrator's
    ///     <c>Error in node '…': </c> prefix chain stripped. Never the stack, never the type name.
    /// </summary>
    internal static string ExtractNodeErrorMessage(Exception exception)
    {
        PipelineExecutionException? innermost = null;
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is PipelineExecutionException pipelineException)
            {
                innermost = pipelineException;
            }
        }

        var message = innermost?.Message ?? exception.Message;
        if (exception is DataPipelineException || innermost == null)
        {
            message = StripNodePrefixes(message);
        }

        return string.IsNullOrWhiteSpace(message) ? exception.GetType().Name : message;
    }

    private const string NodePrefixStart = "Error in node '";

    private static string StripNodePrefixes(string message)
    {
        while (message.StartsWith(NodePrefixStart, StringComparison.Ordinal))
        {
            var end = message.IndexOf("': ", NodePrefixStart.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }

            message = message[(end + 3)..];
        }

        return message;
    }
    
    /// <summary>
    /// Reads the raw bearer token out of the <c>Authorization</c> header, or null when the header is
    /// absent, empty or carries another scheme (Basic, a Bot Framework credential the platform gate
    /// did not evaluate, …). The scheme is checked so a non-bearer credential is never handed on as
    /// if it were one — a delegation request would then fail at the identity service with an
    /// unhelpful error instead of never being attempted.
    ///
    /// 🔴 The returned value is credential material. It is only ever handed to the trigger's execute
    /// delegate via <see cref="TriggerCallerContext" />; it must never be written into the pipeline
    /// data, logged, or included in a response.
    /// </summary>
    private static string? ExtractBearerToken(HttpContext context)
    {
        foreach (var headerValue in context.Request.Headers.Authorization)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
            {
                continue;
            }

            var separator = headerValue.IndexOf(' ');
            if (separator <= 0)
            {
                continue;
            }

            if (!headerValue.AsSpan(0, separator)
                    .Equals("Bearer".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var token = headerValue[(separator + 1)..].Trim();
            if (!string.IsNullOrEmpty(token))
            {
                return token;
            }
        }

        return null;
    }

    /// <summary>
    /// Authorizes the caller of a route and records the decision in the tenant's event log.
    /// An anonymous invocation carries no caller identity and serves public webhooks, so it is
    /// always traced to the adapter log at debug level but only stored as an event when
    /// <see cref="MeshAdapterConfiguration.AuditAnonymousInvocations"/> is set.
    /// </summary>
    private async Task<bool> IsCallerAuthorizedAsync(HttpContext context, HttpRequestOptions route)
    {
        // AB#4924: inbound HTTP routes are published under the adapter's OWN tenant prefix, so
        // this is a process-level fact and DedicatedTenantId is the right source. A pool member
        // publishes no tenant-prefixed routes at all — it has no tenant of its own — so this
        // read yields null there rather than another tenant's id.
        var tenantOfAdapter = adapterOptions.Value.DedicatedTenantId;

        if (route.AllowAnonymous)
        {
            logger.LogDebug("Allowed anonymous {Method} {Route}", route.Method, route.Route);
            if (meshAdapterConfiguration.Value.AuditAnonymousInvocations)
            {
                await eventService.StoreDebugEventAsync(tenantOfAdapter,
                    $"Allowed anonymous {route.Method.ToString().ToUpper()} {route.Route}.");
            }

            return true;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            var credentialsPresented = context.Request.Headers.Authorization.Count > 0;
            var failure = await GetAuthenticationFailureAsync(context);
            var code = BearerChallenge.CodeFor(failure)
                       ?? (credentialsPresented ? BearerChallenge.NotEvaluated : "no_credentials");

            logger.LogWarning("Denied {Method} {Route}: no valid access token ({Reason})",
                route.Method, route.Route, code);
            await eventService.StoreWarningEventAsync(tenantOfAdapter,
                $"Denied {route.Method.ToString().ToUpper()} {route.Route}: no valid access token ({code}).");
            Deny(context, StatusCodes.Status401Unauthorized,
                BearerChallenge.ForInvalidToken(failure, credentialsPresented));
            return false;
        }

        var subject = context.User.FindFirstValue(JwtClaimTypes.Subject)
                      ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var clientId = context.User.FindFirstValue(ClientIdClaim);
        var tenantId = context.User.FindFirstValue(TenantIdClaim);

        // AB#6054: an agent acts only through its MCP mandate; its token reaches no inbound route, whatever roles or
        // tenant it carries. Checked before the tenant and role checks, in every mode of the service-token rule.
        if (IsAgentToken(context.User))
        {
            logger.LogWarning("Denied {Method} {Route} for client {ClientId}: agent token ({Code})",
                route.Method, route.Route, clientId, BearerChallenge.AgentTokenNotAccepted);
            await eventService.StoreWarningEventAsync(tenantOfAdapter,
                $"Denied {route.Method.ToString().ToUpper()} {route.Route} for client {clientId}: agent tokens are accepted only by the MCP agent endpoint.");
            Deny(context, StatusCodes.Status403Forbidden,
                BearerChallenge.ForInsufficientScope(BearerChallenge.AgentTokenNotAccepted, []));
            return false;
        }

        // An adapter serves exactly one tenant, so a token minted for another tenant of the same
        // installation must not reach its routes - and this runs before the role check, so the
        // role names of another tenant never matter. Both kinds of token are compared: since
        // AB#5032 identity stamps tenant_id on client-credentials tokens too (AB#5628).
        // allowed_tenants is deliberately ignored - it drives tenant selection, not
        // authorization. Same rule as TenantAuthorizationMiddleware in octo-common-services.
        if (subject == null)
        {
            if (!await AllowServiceTokenAsync(context, route, tenantOfAdapter, clientId, tenantId))
            {
                return false;
            }
        }
        else if (!string.Equals(tenantId, tenantOfAdapter, StringComparison.OrdinalIgnoreCase))
        {
            // A missing claim is a different story than a foreign tenant, and the audit trail is
            // read by an operator - naming tenant '' would leave them guessing which one it was.
            var reason = string.IsNullOrEmpty(tenantId)
                ? "the user token carries no tenant claim"
                : $"the token of tenant '{tenantId}' does not serve this tenant";

            // The service log names the caller by its client id, never the sub; the tenant's own event
            // store keeps the subject.
            logger.LogWarning("Denied {Method} {Route} for a user token of client {ClientId} of tenant {Tenant}: {Reason}",
                route.Method, route.Route, RtLoggableCaller.ClientName(RtLoggableCaller.ClientIdFrom(context.User)),
                tenantOfAdapter, reason);
            await eventService.StoreWarningEventAsync(tenantOfAdapter,
                $"Denied {route.Method.ToString().ToUpper()} {route.Route} for subject {subject}: {reason}.");
            Deny(context, StatusCodes.Status403Forbidden,
                BearerChallenge.ForInsufficientScope(BearerChallenge.TenantMismatch, []));
            return false;
        }

        // A service token has no subject; the client id is what identifies it in the audit trail.
        var tokenKind = subject == null ? "service" : "user";
        subject ??= clientId;
        // The same strict reader as the session's client id, so one request names one client in every line.
        var loggedClientId = RtLoggableCaller.ClientName(RtLoggableCaller.ClientIdFrom(context.User));

        // A blank entry cannot match a role and would make IsInRole throw, so it is
        // skipped rather than answered with a 500 - a malformed list denies access.
        if (route.RequiredRoles.Length > 0 &&
            !route.RequiredRoles.Any(role => !string.IsNullOrWhiteSpace(role) && context.User.IsInRole(role)))
        {
            logger.LogWarning("Denied {Method} {Route} for a {TokenKind} token of client {ClientId}: none of the roles {RequiredRoles}",
                route.Method, route.Route, tokenKind, loggedClientId, route.RequiredRoles);
            await eventService.StoreWarningEventAsync(tenantOfAdapter,
                $"Denied {route.Method.ToString().ToUpper()} {route.Route} for subject {subject}: " +
                $"none of the required roles {string.Join(", ", route.RequiredRoles)}.");
            Deny(context, StatusCodes.Status403Forbidden,
                BearerChallenge.ForInsufficientScope(BearerChallenge.RoleMissing, route.RequiredRoles));
            return false;
        }

        var roles = context.User.FindAll(JwtClaimTypes.Role).Select(c => c.Value).ToArray();
        logger.LogInformation(
            "Allowed {Method} {Route} for a {TokenKind} token of client {ClientId} of tenant {Tenant} with roles {Roles}",
            route.Method, route.Route, tokenKind, loggedClientId, RtLoggableCaller.Name(tenantId),
            RtLoggableCaller.Roles(roles));
        await eventService.StoreInformationEventAsync(tenantOfAdapter,
            $"Allowed {route.Method.ToString().ToUpper()} {route.Route} for subject {subject} " +
            $"of tenant '{tenantId}' with roles {string.Join(", ", roles)}.");
        return true;
    }

    /// <summary>
    /// Decides whether a service token (no subject) may call a route of this adapter's tenant
    /// (AB#5628). Its <c>tenant_id</c> must name the adapter tenant; a token without one cannot be
    /// attributed to a tenant and is refused (fail closed). In
    /// <see cref="ServiceTokenEnforcementMode.Warn"/> the request passes but the decision an
    /// enforcing run would take is logged and recorded. Returns <c>false</c> after answering the
    /// request with <c>403</c>.
    /// </summary>
    /// <remarks>
    /// There is deliberately no cross-tenant allow-list as in octo-common-services: the platform
    /// workers it exists for mint tenant-bound tokens, and that list is expected to stay empty
    /// there too. A route that has to serve another tenant's machine is a design question, not a
    /// configuration one.
    /// </remarks>
    private async Task<bool> AllowServiceTokenAsync(HttpContext context, HttpRequestOptions route,
        string? tenantOfAdapter, string? clientId, string? tokenTenantId)
    {
        // A token without a tenant never matches, not even an adapter whose tenant is unset.
        if (!string.IsNullOrEmpty(tokenTenantId) &&
            string.Equals(tokenTenantId, tenantOfAdapter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var reason = string.IsNullOrEmpty(tokenTenantId)
            ? "the service token carries no tenant claim"
            : $"the service token of tenant '{tokenTenantId}' does not serve this tenant";
        var client = clientId ?? "<none>";

        if (meshAdapterConfiguration.Value.ServiceTokenEnforcement == ServiceTokenEnforcementMode.Warn)
        {
            logger.LogWarning(
                "Allowed {Method} {Route} for client {ClientId} of tenant {Tenant}, but it would be denied with " +
                "ServiceTokenEnforcement=Enforce: {Reason}",
                route.Method, route.Route, client, tenantOfAdapter, reason);
            await eventService.StoreWarningEventAsync(tenantOfAdapter,
                $"Allowed {route.Method.ToString().ToUpper()} {route.Route} for client {client}, but it would be " +
                $"denied with ServiceTokenEnforcement=Enforce: {reason}.");
            return true;
        }

        logger.LogWarning("Denied {Method} {Route} for client {ClientId} of tenant {Tenant}: {Reason}",
            route.Method, route.Route, client, tenantOfAdapter, reason);
        await eventService.StoreWarningEventAsync(tenantOfAdapter,
            $"Denied {route.Method.ToString().ToUpper()} {route.Route} for client {client}: {reason}.");
        Deny(context, StatusCodes.Status403Forbidden,
            BearerChallenge.ForInsufficientScope(BearerChallenge.TenantMismatch, []));
        return false;
    }

    /// <summary>
    /// Reads why token validation failed. The principal carries the outcome but not the reason,
    /// which lives on the <see cref="AuthenticateResult" />; the handler caches it, so asking
    /// here does not validate the token a second time.
    ///
    /// Absent authentication services are answered with null rather than an exception: a host
    /// that never registered the scheme still denies the request, and a bare challenge is the
    /// honest response when nothing inspected the credentials.
    /// </summary>
    private async Task<Exception?> GetAuthenticationFailureAsync(HttpContext context)
    {
        if (context.RequestServices?.GetService<IAuthenticationService>() == null)
        {
            return null;
        }

        try
        {
            var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            return result.Failure;
        }
        catch (Exception ex)
        {
            // Asking here re-enters machinery the request may have deliberately skipped: when no
            // identity service is configured the authentication middleware is not wired at all,
            // yet the scheme stays registered and resolvable. Diagnosing a denial must never be
            // able to turn it into a 500 - that failure mode is the reason this whole change
            // exists. Without a reason the caller gets the not-evaluated code instead.
            logger.LogDebug(ex, "Could not read the authentication failure; denying without a reason");
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="principal" /> carries the agent scope, in either encoding of <c>scope</c> (one claim per
    /// scope or one space-delimited claim).
    /// </summary>
    internal static bool IsAgentToken(ClaimsPrincipal principal) =>
        principal.FindAll("scope")
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Contains(AgentScope, StringComparer.Ordinal);

    /// <summary>
    /// Answers a denied request with the status and the challenge that names the reason.
    /// </summary>
    private static void Deny(HttpContext context, int statusCode, string challenge)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.WWWAuthenticate = challenge;

        // WWW-Authenticate is not a CORS-safelisted response header. Without this the challenge
        // reaches the browser but no script may read it, which would leave every Angular caller
        // exactly as blind as before while the wire looks correct.
        var exposed = context.Response.Headers.AccessControlExposeHeaders;
        if (!exposed.Any(value => value != null &&
                                  value.Contains("WWW-Authenticate", StringComparison.OrdinalIgnoreCase)))
        {
            context.Response.Headers.Append("Access-Control-Expose-Headers", "WWW-Authenticate");
        }
    }

    private string GetUri(string uri)
    {
        // AB#4924: the route prefix is the adapter's OWN tenant — see IsCallerAuthorizedAsync.
        return $"/{adapterOptions.Value.DedicatedTenantId?.ToLower()}{uri.ToLower()}";
    }
    
    /// <summary>
    /// The media type without its parameters is <c>application/json</c> or carries the structured
    /// syntax suffix <c>+json</c> (RFC 9110, section 8.3.1; RFC 6839). Compared case-insensitively.
    /// </summary>
    internal static bool IsJsonMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) ||
            !Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            mediaType.MediaType.Value is not { } value)
        {
            return false;
        }

        return value.Equals(MimeTypes.MimeTypeJson, StringComparison.OrdinalIgnoreCase) ||
               (value.StartsWith("application/", StringComparison.OrdinalIgnoreCase) &&
                value.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseJson(string text, out JsonNode? node)
    {
        try
        {
            node = JsonNode.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            node = null;
            return false;
        }
    }

    private static bool IsTextBasedContentType(string contentType)
    {
        if (string.IsNullOrEmpty(contentType))
            return false;
            
        var lowerContentType = contentType.ToLowerInvariant();
        
        // Common text-based content types
        return lowerContentType.Contains("text/") ||
               lowerContentType.Contains("application/json") ||
               lowerContentType.Contains("application/xml") ||
               lowerContentType.Contains("application/javascript") ||
               lowerContentType.Contains("application/x-www-form-urlencoded") ||
               lowerContentType.Contains("+xml") ||
               lowerContentType.Contains("+json");
    }
}