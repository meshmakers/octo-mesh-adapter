using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services;

/// <summary>
///     Creates the <c>Pipeline.Deploy-1</c> client of <c>DeployPipeline@1</c> for one service account token (AB#9563), on
///     the asset repository named by <see cref="AdapterOptions.AssetRepositoryServicesUri" />.
/// </summary>
/// <remarks>
///     <para>
///         The switch is per adapter: <see cref="IsConfigured" /> is <c>true</c> exactly when the adapter's options carry
///         an asset repository URI. Without it the node keeps the REST call of the communication controller, as before.
///         There is no global flag.
///     </para>
///     <para>
///         Like <see cref="IServiceAccountCommunicationClientFactory" /> (AB#8699), every call gets a client with a token
///         holder of its own: the service account's token never enters the adapter's process-wide token holder.
///     </para>
/// </remarks>
internal interface IServiceAccountPipelineDeployMethodFactory
{
    /// <summary>Whether the adapter knows its asset repository, i.e. deploys through the CK method.</summary>
    bool IsConfigured { get; }

    /// <summary>Creates a client that calls the method in <paramref name="tenantId" /> as <paramref name="accessToken" />.</summary>
    /// <param name="tenantId">The tenant of the executing pipeline (the method runs there).</param>
    /// <param name="accessToken">The service account's token. Credential material — never log it.</param>
    /// <exception cref="InvalidOperationException">When <see cref="IsConfigured" /> is <c>false</c>.</exception>
    IPipelineDeployMethod Create(string tenantId, string accessToken);
}

/// <inheritdoc />
internal sealed class ServiceAccountPipelineDeployMethodFactory(IOptions<AdapterOptions> options)
    : IServiceAccountPipelineDeployMethodFactory
{
    /// <inheritdoc />
    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.AssetRepositoryServicesUri);

    /// <inheritdoc />
    public IPipelineDeployMethod Create(string tenantId, string accessToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        if (!IsConfigured)
        {
            throw new InvalidOperationException(
                "Adapter:AssetRepositoryServicesUri is not set; DeployPipeline@1 uses the REST call.");
        }

        var tenantClient = new TenantClient(
            new TenantClientOptions { EndpointUri = options.Value.AssetRepositoryServicesUri, TenantId = tenantId },
            new ServiceClientAccessToken { AccessToken = accessToken });
        return new PipelineDeployMethodClient(tenantClient);
    }
}
