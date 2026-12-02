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
///         an asset repository URI that holds the invariant of <see cref="AssetRepositoryUriPolicy" /> (https unless the
///         host is cluster-internal, AB#10404). Without a URI the node keeps the REST call of the communication controller,
///         as before; with a refused one (<see cref="IsRefused" />) it deploys nothing. There is no global flag.
///     </para>
///     <para>
///         Like <see cref="IServiceAccountCommunicationClientFactory" /> (AB#8699), every call gets a client with a token
///         holder of its own: the service account's token never enters the adapter's process-wide token holder.
///     </para>
/// </remarks>
internal interface IServiceAccountPipelineDeployMethodFactory
{
    /// <summary>
    ///     Whether the adapter knows its asset repository, i.e. deploys through the CK method: the URI is set and holds the
    ///     invariant of <see cref="AssetRepositoryUriPolicy" /> (AB#10404).
    /// </summary>
    bool IsConfigured { get; }

    /// <summary>
    ///     Whether the URI is set but breaks the invariant (plain http to a host that is not cluster-internal, user info,
    ///     a host outside <c>[A-Za-z0-9.-]</c>, ...). <c>DeployPipeline@1</c> then deploys nothing and sends no token,
    ///     neither to that URI nor through the REST call (AB#10404).
    /// </summary>
    bool IsRefused { get; }

    /// <summary>The reason of a refusal, without the value; <c>null</c> unless <see cref="IsRefused" />.</summary>
    string? RefusalReason { get; }

    /// <summary>Creates a client that calls the method in <paramref name="tenantId" /> as <paramref name="accessToken" />.</summary>
    /// <param name="tenantId">The tenant of the executing pipeline (the method runs there).</param>
    /// <param name="accessToken">The service account's token. Credential material — never log it.</param>
    /// <exception cref="InvalidOperationException">When <see cref="IsConfigured" /> is <c>false</c> (unset or refused).</exception>
    IPipelineDeployMethod Create(string tenantId, string accessToken);
}

/// <inheritdoc />
internal sealed class ServiceAccountPipelineDeployMethodFactory(IOptions<AdapterOptions> options)
    : IServiceAccountPipelineDeployMethodFactory
{
    // Not trimmed: the chart renders the value as it is, and a value with blanks is refused rather than repaired.
    private AssetRepositoryUriVerdict Verdict => AssetRepositoryUriPolicy.Evaluate(options.Value.AssetRepositoryServicesUri);

    /// <inheritdoc />
    public bool IsConfigured => Verdict == AssetRepositoryUriVerdict.Accepted;

    /// <inheritdoc />
    public bool IsRefused => AssetRepositoryUriPolicy.ReasonOf(Verdict) != null;

    /// <inheritdoc />
    public string? RefusalReason => AssetRepositoryUriPolicy.ReasonOf(Verdict);

    /// <inheritdoc />
    public IPipelineDeployMethod Create(string tenantId, string accessToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        if (!IsConfigured)
        {
            // Never the value: it may carry user info.
            throw new InvalidOperationException(IsRefused
                ? $"Adapter:AssetRepositoryServicesUri is refused (value not shown): {RefusalReason}."
                : "Adapter:AssetRepositoryServicesUri is not set; DeployPipeline@1 uses the REST call.");
        }

        var tenantClient = new TenantClient(
            new TenantClientOptions { EndpointUri = options.Value.AssetRepositoryServicesUri, TenantId = tenantId },
            new ServiceClientAccessToken { AccessToken = accessToken });
        return new PipelineDeployMethodClient(tenantClient);
    }
}
