using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Microsoft.Extensions.Logging;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;

[NodeConfiguration(typeof(FromHttpRequestNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class FromHttpRequestNode(ILogger<FromHttpRequestNode> logger, IHttpRouteService httpRouteService)
    : ITriggerPipelineNode
{
    private HttpRouteHandle? _routeHandle;

    public Task StartAsync(ITriggerContext context)
    {
        var c = context.NodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration>();

        var requestOptions = new HttpRouteOptions(c.Path, c.Method, async (input, caller) =>
        {
            try
            {
                var result = await context.ExecuteAsync(new ExecutePipelineOptions(DateTime.UtcNow)
                {
                    RefusalIsAnswered = true,
                    StartCancellation = caller.RequestAborted,
                    IsSameTrigger = t => t is FromHttpRequestNodeConfiguration other && other.Method == c.Method &&
                                         string.Equals(other.Path, c.Path, StringComparison.OrdinalIgnoreCase)
                }, input);
                if (result == null)
                {
                    return null;
                }

                return JsonSerializer.SerializeToNode(result, SystemTextJsonOptions.Default);
            }
            catch (PipelineRunRefusedException)
            {
                // Not a failed run. The route service answers it.
                throw;
            }
            catch (RuntimeRepositoryException ex)
            {
                var messages = ex.OperationResult.GetMessages();
                var o = new OperationFailedErrorDto(ex.Message,
                    [new FailedDetailsDto { Code = null, Description = messages }]);
                return JsonSerializer.SerializeToNode(o, SystemTextJsonOptions.Default);
            }
            catch (Exception e)
            {
                logger.LogPipelineRunFailure(e, "Failed to execute pipeline");

                // Ensure we return an error response
                throw;
            }
        }, allowAnonymous: true, requiredRoles: [], receivesCredentialHeaders: false);
        _routeHandle = httpRouteService.CreateRoute(requestOptions);

        return Task.CompletedTask;
    }

    public Task StopAsync(ITriggerContext context)
    {
        _routeHandle?.Dispose();
        return Task.CompletedTask;
    }
}