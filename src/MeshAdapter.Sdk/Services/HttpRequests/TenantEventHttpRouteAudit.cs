using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;

/// <summary>
/// The audit of the central mesh adapter's HTTP trigger routes: the tenant's event log. Registered as the SDK route
/// service's <see cref="IHttpRouteAudit" /> before <c>AddHttpRequestTrigger()</c>, so the SDK's log-only default
/// never applies in this adapter.
/// </summary>
/// <remarks>
/// The decisions on single requests (allowed, denied) are recorded by <see cref="IdentityTokenCallerCheck" />,
/// which knows the caller; this audit adds nothing per request.
/// </remarks>
internal sealed class TenantEventHttpRouteAudit(IAdapterEventService eventService) : IHttpRouteAudit
{
    /// <summary>
    /// An unauthenticated route is a standing exposure, not a per-request occurrence, so the fact that one exists is
    /// audited once per deployment - where an operator can find it.
    /// </summary>
    public async Task RouteRegisteredAsync(string tenantId, HttpRouteOptions route)
    {
        if (route.AllowAnonymous)
        {
            await eventService.StoreInformationEventAsync(tenantId,
                $"Route {route.Method.ToString().ToUpper()} {route.Route} registered without authentication.");
        }
    }

    /// <inheritdoc />
    public Task RequestCompletedAsync(HttpRouteAuditEntry entry) => Task.CompletedTask;
}
