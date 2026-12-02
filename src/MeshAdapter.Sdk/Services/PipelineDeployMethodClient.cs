using System.Text.Json.Serialization;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services;

/// <summary>
///     The CK method <c>System.Communication/Pipeline.Deploy-1</c> as one call (AB#9563): the deploy of
///     <c>DeployPipeline@1</c> once the adapter knows its asset repository.
/// </summary>
internal interface IPipelineDeployMethod
{
    /// <summary>
    ///     Validates, persists and deploys the pipeline <paramref name="pipelineRtId" /> to the adapter
    ///     <paramref name="adapterRtId" /> with <paramref name="pipelineDefinition" />. A declared error of the method
    ///     comes back as <see cref="CkMethodResult.Error" />; every other refusal (e.g. <c>METHOD_FORBIDDEN</c>) is thrown
    ///     as <see cref="CkMethodCallException" />, transport errors as before.
    /// </summary>
    /// <param name="pipelineRtId">Runtime id of the pipeline (the method's target).</param>
    /// <param name="adapterRtId">Runtime id of the adapter to deploy to.</param>
    /// <param name="pipelineDefinition">The definition (YAML). Sensitive — never logged.</param>
    Task<CkMethodResult> DeployAsync(string pipelineRtId, string adapterRtId, string pipelineDefinition);
}

/// <summary>
///     A hand-written method client of <c>System.Communication/Pipeline.Deploy-1</c> on the shared base of the generated
///     CK method clients (<see cref="CkMethodClientBase" />, octo-sdk). The adapter generates no GraphQL DTOs, so the one
///     document it needs is written here exactly as the generator writes it (<c>MethodClientCodeGenerator</c>: operation
///     <c>SystemCommunicationPipelineDeploy</c>, field <c>runtime.systemCommunicationPipelines.deploy</c>, input type
///     <c>SystemCommunicationPipelineDeployMethodInput</c>; the same field the octo-cli <c>DeployPipeline</c> command
///     calls). A test pins the document.
/// </summary>
internal sealed class PipelineDeployMethodClient(ITenantClient tenantClient)
    : CkMethodClientBase(tenantClient), IPipelineDeployMethod
{
    /// <summary>The tenant client the calls go through (the factory's endpoint and tenant; read by tests).</summary>
    internal ITenantClient Tenant => TenantClient;

    /// <summary>Qualified id of the CK method.</summary>
    public const string DeployMethodId = "System.Communication/Pipeline.Deploy-1";

    /// <summary>The operation name of <see cref="DeployDocument" />.</summary>
    public const string DeployOperationName = "SystemCommunicationPipelineDeploy";

    /// <summary>The GraphQL document <see cref="DeployAsync" /> sends.</summary>
    public const string DeployDocument =
        "mutation SystemCommunicationPipelineDeploy($rtId: OctoObjectId!, $input: SystemCommunicationPipelineDeployMethodInput, $idempotencyKey: String) { " +
        "runtime { systemCommunicationPipelines { deploy(rtId: $rtId, input: $input, idempotencyKey: $idempotencyKey) { invocationId } } } }";

    /// <summary>The error codes <c>Pipeline.Deploy-1</c> declares (System.Communication <c>types/pipeline.yaml</c>).</summary>
    public static readonly IReadOnlyCollection<string> DeclaredErrorCodes =
        ["PIPELINE_ADAPTER_NOT_ASSIGNED", "PIPELINE_DEPLOY_REJECTED", "PIPELINE_DEPLOY_FAILED"];

    /// <inheritdoc />
    public Task<CkMethodResult> DeployAsync(string pipelineRtId, string adapterRtId, string pipelineDefinition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineRtId);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterRtId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineDefinition);

        return InvokeCkMethodAsync<DeployResponse>(DeployMethodId, DeployDocument, DeployOperationName,
            new DeployVariables
            {
                RtId = pipelineRtId,
                Input = new DeployInput { AdapterRtId = adapterRtId, PipelineDefinition = pipelineDefinition }
            },
            DeclaredErrorCodes);
    }

    private sealed class DeployVariables
    {
        [JsonPropertyName("rtId")] public string RtId { get; set; } = string.Empty;

        [JsonPropertyName("input")] public DeployInput Input { get; set; } = new();

        [JsonPropertyName("idempotencyKey")] public string? IdempotencyKey { get; set; }
    }

    private sealed class DeployInput
    {
        [JsonPropertyName("adapterRtId")] public string? AdapterRtId { get; set; }

        [JsonPropertyName("pipelineDefinition")]
        public string? PipelineDefinition { get; set; }
    }

    private sealed class DeployResponse : CkMethodCallResponse;
}
