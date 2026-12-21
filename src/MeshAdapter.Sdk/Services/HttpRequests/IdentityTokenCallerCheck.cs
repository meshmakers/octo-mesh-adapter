using System.Security.Claims;
using Duende.IdentityModel;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;

/// <summary>
/// The caller check of the central mesh adapter's HTTP trigger routes: the identity service's access token
/// (JWT bearer), the adapter's own tenant, agent tokens, service tokens and the required roles, every
/// decision recorded in the tenant's event log. Registered as the SDK route service's
/// <see cref="IHttpRouteCallerCheck" /> before <c>AddHttpRequestTrigger()</c>, so the SDK's site token
/// default never applies in this adapter.
/// </summary>
internal sealed class IdentityTokenCallerCheck(
    IOptions<AdapterOptions> adapterOptions,
    IOptions<MeshAdapterConfiguration> meshAdapterConfiguration,
    IAdapterEventService eventService,
    ILogger<IdentityTokenCallerCheck> logger) : IHttpRouteCallerCheck
{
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
    /// Scope of an agent token. Same value as <c>AgentTokens.AgentScope</c> in octo-common-services, which this
    /// SDK does not reference.
    /// </summary>
    private const string AgentScope = "octo_agent";

    /// <summary>
    /// Every route is accepted when it is published: anonymous routes and required roles are checked per request.
    /// </summary>
    public void ValidateRoute(HttpRouteOptions route)
    {
    }

    /// <summary>
    /// This check has no credential header of its own beyond the credential headers the route service filters.
    /// </summary>
    public bool IsWithheldHeader(string headerName) => false;

    /// <inheritdoc />
    public async Task<TriggerCallerContext?> AuthorizeAsync(HttpContext context, HttpRouteOptions route)
    {
        if (!await IsCallerAuthorizedAsync(context, route))
        {
            return null;
        }

        // The verified caller: a safe subset only - the data root is echoed in the HTTP
        // response and persistable, so no token material may ever travel with it. Exposed to
        // pipeline authors as $.principal (inside ForEach bodies: $.full.principal). An anonymous
        // route gets the caller too when the request carried a valid token.
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return TriggerCallerContext.Anonymous;
        }

        var principalRoles = context.User.FindAll(JwtClaimTypes.Role).Select(c => c.Value).ToArray();
        var verifiedPrincipal = new VerifiedPrincipal(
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

        // The raw token goes to the trigger's execute delegate ONLY - never into the pipeline data.
        // A node that has to act as the caller against another service (delegation /
        // on-behalf-of) needs the token itself as subject_token, but the data root is
        // echoed back in the response, persistable by SetPipelineExecutionResult@1 and shown in
        // the Studio debug panel.
        return new TriggerCallerContext(verifiedPrincipal, ExtractBearerToken(context));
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
    private async Task<bool> IsCallerAuthorizedAsync(HttpContext context, HttpRouteOptions route)
    {
        // Inbound HTTP routes are published under the adapter's OWN tenant prefix, so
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

        // An agent acts only through its MCP mandate; its token reaches no inbound route, whatever roles or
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
        // role names of another tenant never matter. Both kinds of token are compared: identity
        // stamps tenant_id on client-credentials tokens too.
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
    /// Decides whether a service token (no subject) may call a route of this adapter's tenant.
    /// Its <c>tenant_id</c> must name the adapter tenant; a token without one cannot be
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
    private async Task<bool> AllowServiceTokenAsync(HttpContext context, HttpRouteOptions route,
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
}
