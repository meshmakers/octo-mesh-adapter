using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services;

/// <summary>
///     Logs once at startup which path <c>DeployPipeline@1</c> deploys through (AB#9563): the CK method
///     <c>System.Communication/Pipeline.Deploy-1</c> when <c>Adapter:AssetRepositoryServicesUri</c> is set, otherwise the
///     REST call of the communication controller. One INFO line, never a URI, token or secret.
/// </summary>
internal sealed class PipelineDeployPathStartupLog(
    IServiceAccountPipelineDeployMethodFactory methodFactory,
    ILogger<PipelineDeployPathStartupLog> logger) : IHostedService
{
    /// <summary>The line of an adapter without an asset repository URI.</summary>
    public const string RestPathMessage =
        "DeployPipeline@1 deploys through the REST call of the communication controller: Adapter:AssetRepositoryServicesUri is not set (AB#9563)";

    /// <summary>The line of an adapter with an asset repository URI.</summary>
    public const string MethodPathMessage =
        "DeployPipeline@1 deploys through the CK method System.Communication/Pipeline.Deploy-1 (Adapter:AssetRepositoryServicesUri is set, AB#9563)";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (methodFactory.IsConfigured)
        {
            logger.LogInformation(MethodPathMessage);
        }
        else
        {
            logger.LogInformation(RestPathMessage);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
