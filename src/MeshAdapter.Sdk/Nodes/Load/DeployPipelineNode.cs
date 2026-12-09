using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;

/// <summary>
/// Deploys a specific pipeline within the same data flow to its assigned adapter. Reads the pipeline's
/// definition and adapter assignment from the runtime repository, validates the target is within the same
/// data flow and is not the currently executing pipeline.
/// </summary>
/// <remarks>
/// AB#9563: an adapter whose options carry <c>Adapter:AssetRepositoryServicesUri</c> deploys through the CK method
/// <c>System.Communication/Pipeline.Deploy-1</c> (asset repository, GraphQL); without it the REST call of the
/// communication controller stays exactly as before. Both run as the configured service account.
/// </remarks>
[NodeConfiguration(typeof(DeployPipelineNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class DeployPipelineNode(
    NodeDelegate next,
    IMeshEtlContext etlContext,
    IServiceAccountCommunicationClientFactory communicationClientFactory,
    IServiceAccountPipelineDeployMethodFactory deployMethodFactory,
    IServiceAccountTokenService serviceAccountTokenService) : IPipelineNode
{
    private static readonly RtCkId<CkTypeId> PipelineCkTypeId = new("System.Communication/Pipeline");
    private static readonly RtCkId<CkAssociationRoleId> ExecutesRoleId = new("System.Communication/Executes");
    private static readonly RtCkId<CkAssociationRoleId> ParentChildRoleId = new("System/ParentChild");
    private static readonly RtCkId<CkTypeId> AdapterCkTypeId = new("System.Communication/Adapter");
    private static readonly RtCkId<CkTypeId> DataFlowCkTypeId = new("System.Communication/DataFlow");

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<DeployPipelineNodeConfiguration>();

        var targetPipelineRtId = GetPipelineRtId(dataContext, c);
        if (targetPipelineRtId == null)
        {
            nodeContext.Error("Pipeline RtId is not set. Provide PipelineRtId or PipelineRtIdPath.");
            return;
        }

        // Safety: must not deploy itself
        var currentPipelineRtId = etlContext.PipelineRtEntityId.RtId;
        if (targetPipelineRtId.Value == currentPipelineRtId)
        {
            nodeContext.Error("Cannot deploy the currently executing pipeline.");
            return;
        }

        if (nodeContext.PipelineExecutionMode?.IsDryRun == true)
        {
            nodeContext.RecordDryRunIntent(DryRunHonouredLoadNodes.DeployPipeline, new
            {
                targetPipelineRtId = targetPipelineRtId.Value.ToString(),
                currentDataFlowRtId = etlContext.DataFlowRtId.ToString(),
                serviceAccountConfigName = c.ServiceAccountConfigName
            });
            await next(dataContext, nodeContext);
            return;
        }

        // AB#5028 — SYSTEM by decision: the node reads pure platform types (Pipeline, DataFlow,
        // ServiceAccountConfiguration) and then calls the communication controller as the ADAPTER's
        // service identity. It is a service-identity node by construction; a data filter over
        // platform entities has no meaning here.
        using var session = await etlContext.GetSystemSessionAsync();
        session.StartTransaction();

        // Load the target pipeline entity
        var pipelineResult = await etlContext.TenantRepository.GetRtEntitiesByIdAsync(
            session, PipelineCkTypeId, new[] { targetPipelineRtId.Value },
            RtEntityQueryOptions.Create());

        var pipelineEntity = pipelineResult.Items.FirstOrDefault();
        if (pipelineEntity == null)
        {
            nodeContext.Error($"Pipeline {targetPipelineRtId} not found.");
            return;
        }

        // Validate: target pipeline must be in the same data flow
        var currentDataFlowRtId = etlContext.DataFlowRtId;
        var targetDataFlowResults = await etlContext.TenantRepository.GetRtAssociationTargetsAsync(
            session, new[] { targetPipelineRtId.Value }, PipelineCkTypeId,
            ParentChildRoleId, DataFlowCkTypeId, GraphDirections.Outbound, null,
            RtEntityQueryOptions.Create());

        var targetDataFlowRtId = targetDataFlowResults
            .SelectMany(r => r.Value.Items)
            .FirstOrDefault()?.RtId;

        if (targetDataFlowRtId == null || targetDataFlowRtId != currentDataFlowRtId)
        {
            nodeContext.Error(
                $"Pipeline {targetPipelineRtId} does not belong to the current data flow {currentDataFlowRtId}.");
            return;
        }

        // AB#5341: never start what the operator switched off. `DeployDataFlow` has always
        // dropped disabled pipelines from the configuration it pushes, so a disabled pipeline is
        // an UNDEPLOYED one — but this node went straight to the controller, and deploying a
        // disabled pipeline there registers it and starts its triggers. A computation that keeps a
        // trigger's settings fresh (the AB#5341 import-window recompute is the first one) would
        // otherwise resurrect an import nobody enabled, on every tenant that has the pipeline but
        // never turned it on. Skipped, not failed: "the operator switched it off" is a normal
        // state, and the calling pipeline has nothing to repair.
        if (pipelineEntity.GetAttributeValueOrDefault("Enabled") is false)
        {
            nodeContext.Info(
                $"Pipeline {targetPipelineRtId} is disabled and is not deployed.");
            await next(dataContext, nodeContext);
            return;
        }

        // Read pipeline definition
        var pipelineDefinition = pipelineEntity.GetAttributeValueOrDefault("PipelineDefinition") as string;
        if (string.IsNullOrWhiteSpace(pipelineDefinition))
        {
            nodeContext.Error($"Pipeline {targetPipelineRtId} has no pipeline definition.");
            return;
        }

        // Get the adapter assigned via Executes association
        var adapterResults = await etlContext.TenantRepository.GetRtAssociationTargetsAsync(
            session, new[] { targetPipelineRtId.Value }, PipelineCkTypeId,
            ExecutesRoleId, AdapterCkTypeId, GraphDirections.Outbound, null,
            RtEntityQueryOptions.Create());

        var adapterEntity = adapterResults
            .SelectMany(r => r.Value.Items)
            .FirstOrDefault();

        if (adapterEntity == null)
        {
            nodeContext.Error($"Pipeline {targetPipelineRtId} has no assigned adapter (Executes association).");
            return;
        }

        // AB#10404: an asset repository URI that breaks the https-unless-cluster-internal rule is refused before the
        // service account's token is even acquired: no token goes to that URI, and there is no silent fallback to the
        // REST call either (the operator meant the method path). The message never carries the value.
        if (deployMethodFactory.IsRefused)
        {
            nodeContext.Error(
                $"Pipeline {targetPipelineRtId} is not deployed: Adapter:AssetRepositoryServicesUri is refused " +
                $"(value not shown): {deployMethodFactory.RefusalReason}.");
            return;
        }

        // AB#8699: the controller call runs as exactly the configured service account. Its token is
        // RETURNED and handed to a client of its own — never written into the process-wide
        // IServiceClientAccessToken, which is the adapter's own identity and shared by every pipeline.
        // Fail-closed: without the account's token nothing is deployed (before AB#8699 the call went
        // out with whatever token the shared holder carried, often the adapter's own).
        var accessToken = await serviceAccountTokenService.AcquireServiceAccountTokenAsync(
            etlContext.TenantRepository, c.ServiceAccountConfigName);
        if (string.IsNullOrEmpty(accessToken))
        {
            nodeContext.Error(
                $"ServiceAccountConfiguration '{c.ServiceAccountConfigName}' did not yield an access token " +
                $"(see the adapter log for the reason); pipeline {targetPipelineRtId} is not deployed.");
            return;
        }

        nodeContext.RegisterSecret(accessToken);

        // Deploy the pipeline
        nodeContext.Debug($"Deploying pipeline {targetPipelineRtId} to adapter {adapterEntity.RtId}");

        if (deployMethodFactory.IsConfigured)
        {
            // AB#9563: the CK method, in the tenant of the executing pipeline (its service account lives there).
            // Errors carry the method's code: a declared error (PIPELINE_DEPLOY_REJECTED, ...) as the result, every
            // other refusal (METHOD_FORBIDDEN without CommunicationManagement, ...) as CkMethodCallException.
            CkMethodError? error;
            try
            {
                var result = await deployMethodFactory.Create(etlContext.TenantId, accessToken).DeployAsync(
                    targetPipelineRtId.Value.ToString(), adapterEntity.RtId.ToString(), pipelineDefinition);
                error = result.Error;
            }
            catch (CkMethodCallException e)
            {
                error = e.Error;
            }

            if (error != null)
            {
                nodeContext.Error(
                    $"Pipeline {targetPipelineRtId} was not deployed to adapter {adapterEntity.RtId}: {error.Code}: {error.Message}");
                return;
            }
        }
        else
        {
            var communicationServicesClient = communicationClientFactory.Create(accessToken);
            // AB#9053 / AB#9563: the REST call stays for an adapter without Adapter:AssetRepositoryServicesUri. The
            // [Obsolete] warning of the SDK (communication wave 3) is suppressed at exactly this call site; it goes
            // when the REST path is closed (AB#9354).
#pragma warning disable CS0618
            await communicationServicesClient.DeployPipelineAsync(
                adapterEntity.RtId.ToString(),
                targetPipelineRtId.Value.ToString(),
                pipelineDefinition);
#pragma warning restore CS0618
        }

        nodeContext.Info($"Pipeline {targetPipelineRtId} deployed successfully to adapter {adapterEntity.RtId}");

        await next(dataContext, nodeContext);
    }

    private static OctoObjectId? GetPipelineRtId(IDataContext dataContext, DeployPipelineNodeConfiguration config)
    {
        if (config.PipelineRtId != null)
        {
            return config.PipelineRtId.Value;
        }

        if (config.PipelineRtIdPath == null)
        {
            return null;
        }

        return dataContext.Get<OctoObjectId?>(config.PipelineRtIdPath);
    }
}
