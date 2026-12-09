using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Common;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CrossTenant;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services;

/// <summary>
/// ETL context for the mesh adapter
/// </summary>
public class MeshEtlContext : DefaultEtlContext, IMeshEtlContext
{
    private readonly IPipelineIdentityResolver? _identityResolver;
    private readonly ICrossTenantAccessGuard? _crossTenantAccessGuard;

    // Proofs for other tenants live and die with this execution (never shared with another run or caller).
    private readonly CrossTenantProofCache _crossTenantProofs = new();

    /// <summary>
    /// Create a new instance of <see cref="MeshEtlContext"/>
    /// </summary>
    /// <param name="tenantRepository">Tenant repository</param>
    /// <param name="adapterReceivedDateTime">Received date time from the adapter</param>
    /// <param name="tenantId">Tenant identifier</param>
    /// <param name="dataFlowRtId">Data flow runtime identifier</param>
    /// <param name="pipelineExecutionId">Guid that identifies the pipeline execution instance</param>
    /// <param name="pipelineRtEntityId">Pipeline identifier</param>
    /// <param name="externalReceivedDateTime">Date and time when the value was received by an optional external system</param>
    /// <param name="globalConfiguration">Global configuration for the pipeline</param>
    /// <param name="properties">properties that are shared between the different stages of the ETL process and different runs of the pipeline</param>
    /// <param name="verifiedPrincipal">Authenticated caller of the trigger, if any (AB#4975)</param>
    /// <param name="callerAccessToken">
    /// Raw access token the caller presented to the trigger, for nodes that must act as the caller
    /// against another service (delegation / on-behalf-of, AB#5031). Never log it and never write it
    /// into the data context.
    /// </param>
    /// <param name="identityResolver">
    /// Resolves the execution's effective identity for <see cref="GetScopedSessionAsync" /> (AB#5028).
    /// Optional: without one the context can only offer the trigger-verified caller, and falls back to
    /// <see cref="RtSecurityContext.System" /> — the shape a test or a host that builds the context by
    /// hand gets.
    /// </param>
    /// <param name="callerTrust">
    /// Effective trust of the verified caller (min of enrollment and message trust), so a node can
    /// demand a minimum before delegating (AB#5126). Defaults to
    /// <see cref="Meshmakers.Octo.Sdk.Common.Services.CallerTrustLevel.None" /> — no verified caller.
    /// </param>
    /// <param name="methodInvocation">
    /// Marker of a run started by a Construction Kit method invocation (AB#7462); <c>null</c> for
    /// every other run. A per-execution side channel, never part of <c>properties</c>.
    /// </param>
    /// <param name="crossTenantAccessGuard">
    /// The guard <see cref="OpenTenantAsync" /> delegates to; <c>null</c> refuses every cross-tenant access.
    /// </param>
    public MeshEtlContext(string tenantId, ITenantRepository tenantRepository,
        OctoObjectId dataFlowRtId, Guid pipelineExecutionId, RtEntityId pipelineRtEntityId, DateTime adapterReceivedDateTime, DateTime? externalReceivedDateTime,
        IGlobalConfiguration globalConfiguration, IDictionary<string, object?> properties,
        Meshmakers.Octo.Sdk.Common.Services.VerifiedPrincipal? verifiedPrincipal = null,
        string? callerAccessToken = null,
        IPipelineIdentityResolver? identityResolver = null,
        Meshmakers.Octo.Sdk.Common.Services.CallerTrustLevel callerTrust = Meshmakers.Octo.Sdk.Common.Services.CallerTrustLevel.None,
        ExecutePipelineMethodInvocation? methodInvocation = null,
        ICrossTenantAccessGuard? crossTenantAccessGuard = null)
        : base(tenantId, dataFlowRtId, pipelineExecutionId, pipelineRtEntityId, adapterReceivedDateTime, externalReceivedDateTime, globalConfiguration, properties, verifiedPrincipal, callerAccessToken, callerTrust)
    {
        TenantRepository = tenantRepository;
        _identityResolver = identityResolver;
        MethodInvocation = methodInvocation;
        _crossTenantAccessGuard = crossTenantAccessGuard;
    }

    /// <inheritdoc />
    public ITenantRepository TenantRepository { get; }

    /// <inheritdoc />
    public ExecutePipelineMethodInvocation? MethodInvocation { get; }

    /// <inheritdoc />
    public async Task<IOctoSession> GetScopedSessionAsync()
    {
        return await TenantRepository.GetSessionAsync(await ResolveSecurityContextAsync());
    }

    /// <inheritdoc />
    public Task<IOctoSession> GetSystemSessionAsync()
    {
        // Not TenantRepository.GetSessionAsync(): naming RtSecurityContext.System explicitly is what
        // makes "this node is system by decision" visible at the call site and in a test.
        return TenantRepository.GetSessionAsync(RtSecurityContext.System);
    }

    /// <inheritdoc />
    public Task<IOctoSession> GetSessionForAsync(NodeExecutionIdentity identity)
    {
        // 🔴 AB#5128 seam: ServiceAccount / System are elevations and are ungated here until AB#5128
        // adds the deploy-time authorization check on the projection / deploy path. See IMeshEtlContext.
        return identity switch
        {
            NodeExecutionIdentity.ServiceAccount => GetServiceAccountSessionAsync(),
            NodeExecutionIdentity.System => GetSystemSessionAsync(),
            // Caller — and any unrecognised value — fall to the scoped session, so a missing or
            // future-added identity can never silently elevate (AB#5127).
            _ => GetScopedSessionAsync()
        };
    }

    /// <summary>
    ///     Opens a session as the pipeline's effective service account with its full roles, even when
    ///     a caller principal is present (AB#5127). Distinct from <see cref="GetScopedSessionAsync" />,
    ///     which would prefer the caller.
    /// </summary>
    private async Task<IOctoSession> GetServiceAccountSessionAsync()
    {
        return await TenantRepository.GetSessionAsync(await ResolveServiceAccountContextAsync());
    }

    /// <inheritdoc />
    public IOctoSession GetScopedSession()
    {
        return TenantRepository.GetSession(ResolveSecurityContextAsync().AsTask().GetAwaiter().GetResult());
    }

    /// <inheritdoc />
    public IOctoSession GetSystemSession()
    {
        return TenantRepository.GetSession(RtSecurityContext.System);
    }

    /// <inheritdoc />
    public Task<ICrossTenantAccess> OpenTenantAsync(TenantTargetConfiguration target, NodeExecutionIdentity identity,
        IDataContext dataContext, INodeContext nodeContext)
    {
        if (_crossTenantAccessGuard == null)
        {
            // Not wired (a hand-built context): never open another tenant.
            return Task.FromException<ICrossTenantAccess>(CrossTenantAccessDeniedException.Forbidden(
                nodeContext.NodePath.ToString(), target.Relation?.ToString() ?? "(none)",
                CrossTenantRefusalReason.TargetUnverifiable));
        }

        // The source is the registration's tenant (TenantId), never the adapter's own one: a pool member executes
        // pipelines of many tenants.
        return _crossTenantAccessGuard.OpenAsync(new CrossTenantAccessRequest(TenantId, target, identity, dataContext,
            nodeContext.NodePath.ToString(), VerifiedPrincipal, CallerAccessToken, _identityResolver,
            GlobalConfiguration, _crossTenantProofs));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListChildTenantsAsync(INodeContext nodeContext)
    {
        if (_crossTenantAccessGuard == null)
        {
            return Task.FromException<IReadOnlyList<string>>(CrossTenantAccessDeniedException.Forbidden(
                nodeContext.NodePath.ToString(), "Child", CrossTenantRefusalReason.TargetUnverifiable));
        }

        return _crossTenantAccessGuard.ListChildTenantsAsync(TenantId, nodeContext.NodePath.ToString());
    }

    private ValueTask<RtSecurityContext> ResolveSecurityContextAsync()
    {
        if (_identityResolver != null)
        {
            return _identityResolver.ResolveAsync();
        }

        // No resolver wired: the caller is still the most specific identity available, and without
        // one there is nothing left but the system context.
        return ValueTask.FromResult(VerifiedPrincipal == null
            ? RtSecurityContext.System
            : RtSecurityContext.ForUser(VerifiedPrincipal.SubjectId, VerifiedPrincipal.Roles)
                .WithClientId(VerifiedPrincipal.ClientId));
    }

    /// <inheritdoc />
    public async ValueTask<string?> GetServiceIdentitySubjectIdAsync()
    {
        var context = await ResolveServiceAccountContextAsync();
        return context.IsSystem ? null : context.SubjectId;
    }

    /// <inheritdoc />
    public ValueTask<string?> GetLlmGatewayTokenAsync()
    {
        // No resolver wired: no service account, no gateway token (the node fails closed).
        return _identityResolver?.AcquireLlmGatewayTokenAsync() ?? ValueTask.FromResult<string?>(null);
    }

    private ValueTask<RtSecurityContext> ResolveServiceAccountContextAsync()
    {
        if (_identityResolver != null)
        {
            return _identityResolver.ResolveServiceAccountAsync();
        }

        // No resolver wired (a test or a host that builds the context by hand): there is no
        // service-account source here, so the best non-caller identity available is the system
        // context. A caller, when one exists, is deliberately NOT used — ServiceAccount means "not
        // the caller".
        return ValueTask.FromResult(RtSecurityContext.System);
    }
}
