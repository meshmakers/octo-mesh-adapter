using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;

/// <summary>
/// Runs the pipeline for one batch of a polling trigger. A batch whose run a Fail@1 node ended on purpose
/// counts as processed: it is no polling error, so the trigger reports no error line and keeps its poll interval.
/// The orchestrator has already logged that run as one warning.
/// </summary>
internal static class BatchTriggerExecution
{
    public static async Task ExecuteBatchAsync(this ITriggerContext context, ExecutePipelineOptions options,
        object batch, ILogger logger)
    {
        try
        {
            await context.ExecuteAsync(options, batch);
        }
        catch (Exception runFailure) when (runFailure.IsFailedOnPurpose())
        {
            logger.LogDebug("Batch run ended on purpose by Fail@1: {Message}", runFailure.Message);
        }
    }
}
