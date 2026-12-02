using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.ServiceClient;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

/// <summary>
/// Node that triggers the reporting service to generate a report and store it in the tenant's file system.
/// </summary>
/// <remarks>
///     <b>Authenticated as the adapter (AB#7581).</b> The reporting routes <c>generateAndStore</c> and
///     <c>generateAndStoreWithRelatedEntity</c> require a bearer token of the route tenant with the <c>octo_api</c> scope.
///     The node sends the adapter's own service token from the process-wide <see cref="IServiceClientAccessToken" /> —
///     the client-credentials token <c>AdapterAccessTokenService</c> keeps current for the adapter's tenant, or the
///     borrower's token while a pooled adapter runs a leased execution. That is the same identity the adapter presents to
///     every other OctoMesh service, so no new grant exists. The route tenant is the execution's tenant, which is the
///     tenant the token is issued for. Without a token the request goes out anonymously and a node warning says so; an
///     enforcing reporting service then answers 401 and the node fails with a message naming the missing credential.
/// </remarks>
/// <param name="next"></param>
/// <param name="meshAdapterConfiguration"></param>
/// <param name="httpClient"></param>
/// <param name="meshEtlContext"></param>
/// <param name="serviceClientAccessToken">The adapter's service token holder</param>
[NodeConfiguration(typeof(GenerateAndStoreReportNodeConfiguration))]
public class GenerateAndStoreReportNode(
    NodeDelegate next,
    IOptions<MeshAdapterConfiguration> meshAdapterConfiguration,
    HttpClient httpClient,
    IMeshEtlContext meshEtlContext,
    IServiceClientAccessToken serviceClientAccessToken) : IPipelineNode
{
    /// <summary>
    /// run the HTTP request
    /// </summary>
    /// <param name="dataContext"></param>
    /// <param name="nodeContext"></param>
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GenerateAndStoreReportNodeConfiguration>();

        // Validate configuration
        if (!ValidateConfiguration(c, nodeContext))
        {
            return;
        }

        // The default format is never sent: a request without the parameter is what every report service accepts.
        var requestedFormat = c.OutputFormat ?? ReportOutputFormatDto.Pdf;
        var isNonDefaultFormat = requestedFormat != ReportOutputFormatDto.Pdf;

        // Thrown after the try block: its catch-all would otherwise log the failure and end the node quietly, and
        // nodeContext.Error alone does not fail the execution. Only set for a non-Pdf request: a Pdf request keeps
        // logging the error and stopping the branch, exactly as before the output format existed.
        Exception? outputFormatFailure = null;

        // Where a failure happened decides what it means: while preparing nothing was sent, while requesting the
        // report request failed, after the answer the service has already stored the report.
        var phase = ReportPhase.Preparing;

        try
        {
            var isRelatedCkTypeConfigured = CkTypeIdHelper.TryResolveRtCkTypeId(c.RelatedCkTypeId, c.RelatedCkTypeIdPath, dataContext,
                out var relatedCkTypeId);
            var isRtIdConfigured = RtIdHelper.TryResolveRtId(c.RelatedRtId, c.RelatedRtIdPath, dataContext, nodeContext,
                out var relatedRtId);


            var url = meshAdapterConfiguration.Value.ReportingServiceUrl.EnsureEndsWith("/") +
                      $"{meshEtlContext.TenantId}/v1/reports/generateAndStore?" +
                      $"reportUri={c.ReportDefinitionUri}&fileSystemFolderUri={c.FileSystemFolderUri}" +
                      $"&reportFileNamePrefix={c.ReportFileNamePrefix}";
            if (isRelatedCkTypeConfigured && isRtIdConfigured)
            {
                url = meshAdapterConfiguration.Value.ReportingServiceUrl.EnsureEndsWith("/") +
                          $"{meshEtlContext.TenantId}/v1/reports/generateAndStoreWithRelatedEntity?" +
                          $"reportUri={c.ReportDefinitionUri}&fileSystemFolderUri={c.FileSystemFolderUri}" +
                          $"&reportFileNamePrefix={c.ReportFileNamePrefix}&relatedEntityId={relatedCkTypeId}@{relatedRtId}";
            }

            if (isNonDefaultFormat)
            {
                url += $"&outputFormat={requestedFormat}";
            }

            url += AppendReportParameters(dataContext, nodeContext, c.ReportParameters);

            nodeContext.Debug("Making HTTP POST request to {0}", url);

            // Create an HTTP request message
            using var request = new HttpRequestMessage(HttpMethod.Post, url);

            // AB#7581: authenticate as the adapter. Set on the request, never on the shared HttpClient.
            var accessToken = serviceClientAccessToken.AccessToken;
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                nodeContext.Warning(
                    "The adapter has no service access token (Adapter:ClientId / Adapter:IssuerUri not configured or " +
                    "token acquisition failed); the report request is sent without credentials and is refused by a " +
                    "reporting service that enforces authentication");
            }
            else
            {
                // A service that echoes the request in an error body must not leak the token into the log or the
                // failure message.
                nodeContext.RegisterSecret(accessToken);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            }

            // Send the request
            phase = ReportPhase.Requesting;
            using var response = await httpClient.SendAsync(request);

            var responseContent = await response.Content.ReadAsStringAsync();
            phase = ReportPhase.Answered;

            if (response.IsSuccessStatusCode)
            {
                nodeContext.Debug("HTTP request successful. Status: {0}, Response: {1}",
                    response.StatusCode, responseContent);

                JsonNode? responseJson = null;

                try
                {
                    // Only treat the response as JSON when it parses to an object. See
                    // MakeHttpRequestNode for the rationale -- this preserves the
                    // legacy JObject.Parse behavior where scalars and arrays fell
                    // through to the text branch.
                    responseJson = JsonNode.Parse(responseContent) as JsonObject;
                }
                catch (Exception)
                {
                    // this is fine, the response is not JSON
                }

                if (isNonDefaultFormat)
                {
                    var confirmed = GetConfirmedOutputFormat(responseJson);
                    if (!string.Equals(confirmed, requestedFormat.ToString(), StringComparison.OrdinalIgnoreCase))
                    {
                        // An older report service ignores the parameter and stores a PDF; passing that on as the
                        // requested format would hand a PDF to a pipeline that asked for e.g. a workbook.
                        outputFormatFailure = MeshAdapterPipelineExecutionException.ReportOutputFormatNotConfirmed(
                            nodeContext, requestedFormat.ToString(), confirmed);
                    }
                }

                // Store response in data context at the configured path; a mismatching answer does not describe
                // the requested report and is not stored
                if (outputFormatFailure != null)
                {
                    // fails after the try block
                }
                else if (responseJson != null)
                {
                    dataContext.Set(c.TargetPath, responseJson, c.DocumentMode, c.TargetValueKind,
                        c.TargetValueWriteMode);
                }
                else
                {
                    dataContext.Set(c.TargetPath, responseContent, c.DocumentMode, c.TargetValueKind,
                        c.TargetValueWriteMode);
                }
            }
            else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                nodeContext.Error(
                    "The reporting service refused the request with {0}: report generation needs the adapter's service " +
                    "token for tenant '{1}' with the octo_api scope (AB#7581). Token present: {2}. Response: {3}",
                    response.StatusCode, meshEtlContext.TenantId, !string.IsNullOrWhiteSpace(accessToken),
                    responseContent);
                if (!isNonDefaultFormat)
                {
                    return;
                }

                outputFormatFailure = MeshAdapterPipelineExecutionException.ReportRequestFailed(nodeContext,
                    requestedFormat.ToString(), $"{(int)response.StatusCode} {response.StatusCode}", responseContent);
            }
            else
            {
                nodeContext.Error("HTTP request failed. Status: {0}, Response: {1}",
                    response.StatusCode, responseContent);
                if (!isNonDefaultFormat)
                {
                    return;
                }

                outputFormatFailure = MeshAdapterPipelineExecutionException.ReportRequestFailed(nodeContext,
                    requestedFormat.ToString(), $"{(int)response.StatusCode} {response.StatusCode}", responseContent);
            }
        }
        catch (TaskCanceledException ex) when (isNonDefaultFormat && phase == ReportPhase.Requesting)
        {
            // The pipeline hands nodes no cancellation token, so a cancelled HTTP call is the client's timeout
            // (see HttpRequestSender), a failed report request and not a cancellation of the execution.
            nodeContext.Error(ex, "Error making HTTP request");
            outputFormatFailure = MeshAdapterPipelineExecutionException.ReportRequestFailed(nodeContext,
                requestedFormat.ToString(), "timeout",
                "the report service did not answer before the HTTP client timed out; the report may already be " +
                "stored, check the target folder before running the pipeline again");
        }
        catch (OperationCanceledException) when (isNonDefaultFormat)
        {
            // a real cancellation stays a cancellation, it is not a report failure
            throw;
        }
        catch (Exception ex)
        {
            nodeContext.Error(ex, "Error making HTTP request");
            if (!isNonDefaultFormat)
            {
                return;
            }

            outputFormatFailure = phase switch
            {
                ReportPhase.Preparing => MeshAdapterPipelineExecutionException.ReportNotPrepared(nodeContext,
                    requestedFormat.ToString(), ex.GetType().Name, ex.Message),
                ReportPhase.Requesting => MeshAdapterPipelineExecutionException.ReportRequestFailed(nodeContext,
                    requestedFormat.ToString(), ex.GetType().Name, ex.Message,
                    "The request may have reached the report service, so the report may already be stored; check " +
                    "the target folder before running the pipeline again"),
                _ => MeshAdapterPipelineExecutionException.ReportAnsweredButNodeFailed(nodeContext,
                    requestedFormat.ToString(), ex.GetType().Name, ex.Message)
            };
        }

        if (outputFormatFailure != null)
        {
            throw outputFormatFailure;
        }

        await next(dataContext, nodeContext);
    }

    /// <summary>
    /// The output format the report service confirmed, or null when the answer is not a JSON object or does not carry
    /// a text value in <c>outputFormat</c> (matched case-insensitively).
    /// </summary>
    private static string? GetConfirmedOutputFormat(JsonNode? response)
    {
        if (response is not JsonObject responseObject)
        {
            return null;
        }

        foreach (var (name, value) in responseObject)
        {
            if (string.Equals(name, "outputFormat", StringComparison.OrdinalIgnoreCase) &&
                value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
            {
                return text;
            }
        }

        return null;
    }

    private enum ReportPhase
    {
        Preparing,
        Requesting,
        Answered
    }

    private static bool ValidateConfiguration(GenerateAndStoreReportNodeConfiguration config, INodeContext nodeContext)
    {
        // Validate TargetPath
        if (string.IsNullOrWhiteSpace(config.TargetPath))
        {
            nodeContext.Error("TargetPath is not set. Please specify where to store the HTTP response");
            return false;
        }

        // Validate path parameters
        foreach (var pathParam in config.ReportParameters)
        {
            if (string.IsNullOrWhiteSpace(pathParam.Name))
            {
                throw MeshAdapterPipelineExecutionException.PathParameterNameMissing(nodeContext);
            }

            // Would reach the report service as a second outputFormat and select a format the node never verifies.
            if (string.Equals(pathParam.Name.Trim(), "outputFormat", StringComparison.OrdinalIgnoreCase))
            {
                throw MeshAdapterPipelineExecutionException.ReportParameterNameReserved(nodeContext, pathParam.Name);
            }

            if (string.IsNullOrWhiteSpace(pathParam.Value) && string.IsNullOrWhiteSpace(pathParam.ValuePath))
            {
                throw MeshAdapterPipelineExecutionException.PathParameterValueMissing(nodeContext, pathParam.Name);
            }
        }

        if (string.IsNullOrWhiteSpace(config.FileSystemFolderUri))
        {
            throw MeshAdapterPipelineExecutionException.FileSystemFolderUriMissing(nodeContext);
        }

        if (string.IsNullOrWhiteSpace(config.ReportDefinitionUri))
        {
            throw MeshAdapterPipelineExecutionException.ReportDefinitionUriMissing(nodeContext);
        }

        if (string.IsNullOrWhiteSpace(config.ReportFileNamePrefix))
        {
            throw MeshAdapterPipelineExecutionException.ReportFileNamePrefixMissing(nodeContext);
        }

        return true;
    }

    private static string AppendReportParameters(IDataContext dataContext, INodeContext nodeContext,
        List<HttpPathParameter> pathParameters)
    {
        StringBuilder sb = new StringBuilder();
        foreach (var pathParam in pathParameters)
        {
            var value = GetParameterValue(dataContext, pathParam);
            if (value != null)
            {
                sb.Append($"&{pathParam.Name}={value}");
                nodeContext.Debug("Added reporting parameter {0} with value {1}", pathParam.Name, value);
            }
            else
            {
                nodeContext.Warning("Added reporting {0} value is null or empty", pathParam.Name);
            }
        }

        return sb.ToString();
    }

    private static string? GetParameterValue(IDataContext dataContext, HttpPathParameter pathParam)
    {
        if (!string.IsNullOrWhiteSpace(pathParam.Value))
        {
            return pathParam.Value;
        }

        if (!string.IsNullOrWhiteSpace(pathParam.ValuePath))
        {
            var value = dataContext.Get<string>(pathParam.ValuePath);
            return value;
        }

        return null;
    }
}