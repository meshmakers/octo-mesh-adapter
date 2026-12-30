using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Microsoft.Extensions.Hosting;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;

/// <summary>
/// Cron / scheduled trigger. The communication controller registers one recurring send per
/// (trigger, pipeline) whose ticks land in the durable queue
/// <c>octo::bot::pipeline-trigger-{tenant}-{pipelineRtId}</c>; this node consumes that queue.
/// </summary>
/// <remarks>
/// AB#5709: the queue keeps buffering while the adapter is down or hibernated (OnDemand, AB#4918), and
/// the consumer used to take the whole backlog at MassTransit's default prefetch — 20 parallel runs of an
/// hourly pipeline after a 20 h outage. The consumer is now registered latest-only (prefetch 1,
/// concurrency 1, backlog coalesced into the newest tick) unless
/// <see cref="FromPipelineTriggerEventNodeConfiguration.AllowConcurrentExecution" /> opts out. Purely
/// consumer side: the queue keeps its declaration, so no queue migration is needed.
/// <para>
/// With the <c>concurrency</c> setting a tick may have to wait for its run. A new deployment does not end that wait:
/// the endpoint stops, the start goes on waiting in this process and runs with the new definition. Only when the process
/// ends does a waiting tick go back to its queue.
/// </para>
/// </remarks>
[NodeConfiguration(typeof(FromPipelineTriggerEventNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class FromPipelineTriggerEventNode(
    IEventHubControl eventHubControl,
    IDistributionEventHubService distributionEventHubService,
    PipelineRunPolicyResolver policyResolver,
    IPipelineRunStarter pipelineRunStarter,
    IHostApplicationLifetime applicationLifetime)
    : ITriggerPipelineNode
{
    /// <summary>
    /// How long sending a tick back is tried, well below the time an endpoint gets to stop.
    /// </summary>
    private static readonly TimeSpan SendBackTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Pause before a tick goes back that arrived while the process ends, so that it does not circle at full speed.
    /// </summary>
    private static readonly TimeSpan StoppingPause = TimeSpan.FromMilliseconds(100);

    private readonly TaskCompletionSource _deployedAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _processStopping = new();
    private EndpointHandle? _endpointHandle;

    public Task StartAsync(ITriggerContext context)
    {
        var address = GetAddress(context);
        var configuration = context.NodeContext.GetNodeConfiguration<FromPipelineTriggerEventNodeConfiguration>();
        var options = ResolveConsumerOptions(configuration);
        var isGuarded = configuration?.Concurrency != null &&
                        policyResolver.Resolve(configuration).Mode != PipelineRunMode.Parallel;

        _endpointHandle = eventHubControl.RegisterRoutedEventConsumer<PipelineTriggerSchedule>(address,
            async (message, delivery) =>
            {
                if (delivery.CoalescedMessageCount > 0)
                {
                    context.NodeContext.Info(
                        "[{TenantId}] Received; {CoalescedTicks} older pending tick(s) coalesced into this run",
                        message.TenantId, delivery.CoalescedMessageCount);
                }
                else
                {
                    context.NodeContext.Info("[{TenantId}] Received", message.TenantId);
                }

                if (isGuarded)
                {
                    await HandleGuardedTickAsync(context, message);
                    return;
                }

                try
                {
                    await context.ExecuteAsync(CreateOptions());
                }
                catch (Exception ex)
                {
                    LogFailure(context, message, ex);
                }
            }, options);

        return Task.CompletedTask;
    }

    public async Task StopAsync(ITriggerContext context)
    {
        // The stop first, so that no further tick is taken, then the end of the wait it would wait for.
        var stop = _endpointHandle?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        if (applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            await _processStopping.CancelAsync();
        }
        else
        {
            _deployedAgain.TrySetResult();
        }

        await stop;
    }

    /// <summary>
    /// Runs the pipeline for one tick, and acknowledges the tick by returning: after its run, or as soon as the start that
    /// still waits no longer needs this endpoint.
    /// </summary>
    private async Task HandleGuardedTickAsync(ITriggerContext context, PipelineTriggerSchedule message)
    {
        if (_processStopping.IsCancellationRequested)
        {
            await Task.Delay(StoppingPause);
        }

        var options = CreateOptions();
        options.IsSameTrigger = t => t is FromPipelineTriggerEventNodeConfiguration;
        options.StartCancellation = _processStopping.Token;

        var start = context.StartExecutePipelineAsync(options);
        var run = CompleteRunAsync(context, message, options, start);
        await Task.WhenAny(start, _deployedAgain.Task);
        if (start.IsCompleted)
        {
            await run;
            return;
        }

        context.NodeContext.Info(
            "[{TenantId}] The pipeline is deployed again: a waiting tick keeps its place and runs with the new definition",
            message.TenantId);
        _ = KeepWaitingAsync(run);
    }

    private async Task KeepWaitingAsync(Task run)
    {
        await using var registration =
            applicationLifetime.ApplicationStopping.Register(() => _processStopping.Cancel());
        await run;
    }

    /// <summary>
    /// Never throws, because nobody may be left to see it.
    /// </summary>
    private async Task CompleteRunAsync(ITriggerContext context, PipelineTriggerSchedule message,
        ExecutePipelineOptions options, Task<Guid> start)
    {
        try
        {
            await context.EndExecutePipelineAsync(await start);
        }
        catch (PipelineRunCoalescedException)
        {
            context.NodeContext.Info("[{TenantId}] A run is active: this tick is covered by one run after it",
                message.TenantId);
        }
        catch (PipelineRunRefusedException ex) when (ex.Refusal == PipelineRunRefusal.WaitCancelled)
        {
            await SendBackAsync(context, message, options);
        }
        catch (Exception ex)
        {
            LogFailure(context, message, ex);
        }
    }

    /// <summary>
    /// Puts a tick that did not run back into its queue, for the next process. Returns after the broker has confirmed it;
    /// a tick that cannot be sent back is reported as a failed run.
    /// </summary>
    private async Task SendBackAsync(ITriggerContext context, PipelineTriggerSchedule message,
        ExecutePipelineOptions options)
    {
        try
        {
            using var timeout = new CancellationTokenSource(SendBackTimeout);
            // Both tasks: the event hub may tie the confirm of the broker to either of them, and it does not end a send
            // that already waits for the confirm.
            await distributionEventHubService
                .SendAsync(new Uri($"queue:{GetAddress(context)}"), message, timeout.Token).Unwrap()
                .WaitAsync(timeout.Token);
            context.NodeContext.Info("[{TenantId}] The adapter is stopping: a waiting tick was sent back to its queue",
                message.TenantId);
        }
        catch (Exception ex)
        {
            var failure = new PipelineExecutionException(
                "The adapter is stopping and a waiting tick could not be sent back to its queue: the broker did not confirm it. This start did not run.",
                ex);
            LogFailure(context, message, failure);
            await pipelineRunStarter.ReportNotStartedAsync(context, options, Guid.NewGuid(), failure);
        }
    }

    // A cron tick is a scheduled execution, on a dedicated adapter exactly like a leased cron run. The SDK default
    // (Event) is reserved for real bus events; without this the execution history called every cron run "Event".
    private static ExecutePipelineOptions CreateOptions()
    {
        return new ExecutePipelineOptions(DateTime.UtcNow) { TriggerType = PipelineTriggerType.Scheduled };
    }

    private static void LogFailure(ITriggerContext context, PipelineTriggerSchedule message, Exception exception)
    {
        context.NodeContext.PipelineRunFailure(exception, "[{TenantId}] Pipeline execution failed for trigger event",
            message.TenantId);
    }

    private static string GetAddress(ITriggerContext context)
    {
        return
            $"{QueueNames.PipelineTriggerChannelName.ToLower()}-{context.TenantId.ToLower()}-{context.PipelineRtEntityId.RtId.ToString().ToLower()}";
    }

    /// <summary>
    /// Latest-only unless the pipeline explicitly allows overlapping runs. A missing configuration
    /// (older definitions) gets the safe default.
    /// </summary>
    internal static RoutedEventConsumerOptions ResolveConsumerOptions(
        FromPipelineTriggerEventNodeConfiguration? configuration)
    {
        return configuration?.AllowConcurrentExecution == true
            ? RoutedEventConsumerOptions.Default
            : RoutedEventConsumerOptions.LatestOnly;
    }
}
