using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;

/// <summary>
/// Answers a failed operation of the tenant repository (<see cref="RuntimeRepositoryException" />) with its messages
/// as the route's result, as <c>FromHttpRequest@2</c> did before it moved to the SDK. Registered as the SDK route
/// service's <see cref="IHttpRouteErrorMapper" /> before <c>AddHttpRequestTrigger()</c>.
/// </summary>
internal sealed class RuntimeRepositoryHttpRouteErrorMapper : IHttpRouteErrorMapper
{
    /// <inheritdoc />
    public JsonNode? TryMap(Exception exception)
    {
        if (exception is not RuntimeRepositoryException ex)
        {
            return null;
        }

        var messages = ex.OperationResult.GetMessages();
        var o = new OperationFailedErrorDto(ex.Message,
            [new FailedDetailsDto { Code = null, Description = messages }]);
        return JsonSerializer.SerializeToNode(o, SystemTextJsonOptions.Default);
    }
}
