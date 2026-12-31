using System.Collections.Concurrent;
using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
///     The <c>concurrency</c> setting on the cron trigger, with the real guard and the real trigger context: what becomes of
///     a tick that must not start at once, also when the pipeline is deployed again or the adapter stops meanwhile.
/// </summary>
public class FromPipelineTriggerEventNodeConcurrencyTests : IAsyncDisposable
{
    private const string Tenant = "tenant";
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(10);

    private readonly RtEntityId _pipeline = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private readonly FakeTimeProvider _clock = new();
    private readonly IDistributionEventHubService _hub = A.Fake<IDistributionEventHubService>();
    private readonly IEventHubControl _control = A.Fake<IEventHubControl>();
    private readonly IHostApplicationLifetime _lifetime = A.Fake<IHostApplicationLifetime>();
    private readonly CancellationTokenSource _applicationStopping = new();
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly ConcurrentQueue<Run> _runs = new();
    private readonly ConcurrentQueue<(PipelineExecutionStatus Status, string? Error)> _reportedEnds = new();
    private readonly ServiceProvider _provider;

    private PipelineRegistration? _registration;
    private Func<PipelineTriggerSchedule, RoutedEventDeliveryContext, Task>? _consumer;
    private Task _handling = Task.CompletedTask;
    private (FromPipelineTriggerEventNode Node, ITriggerContext Context)? _trigger;
    private int _active;
    private int _mostActive;

    public FromPipelineTriggerEventNodeConcurrencyTests()
    {
        A.CallTo(() => _lifetime.ApplicationStopping).Returns(_applicationStopping.Token);

        // The stop of an endpoint waits for its handler, as the event hub does.
        var endpoint = A.Fake<EndpointHandle>();
        A.CallTo(() => endpoint.DisposeAsync()).ReturnsLazily(() => new ValueTask(_handling));
        A.CallTo(() => _control.RegisterRoutedEventConsumer(A<string>._,
                A<Func<PipelineTriggerSchedule, RoutedEventDeliveryContext, Task>>._, A<RoutedEventConsumerOptions>._))
            .Invokes((string _, Func<PipelineTriggerSchedule, RoutedEventDeliveryContext, Task> handler,
                RoutedEventConsumerOptions _) => _consumer = handler)
            .Returns(endpoint);

        var registry = A.Fake<IPipelineRegistryService>();
        PipelineRegistration? ignored;
        A.CallTo(() => registry.TryGetPipelineRegistration(A<string>._, A<RtEntityId>._, out ignored!))
            .ReturnsLazily(() => Volatile.Read(ref _registration) != null)
            .AssignsOutAndRefParametersLazily((string _, RtEntityId _, PipelineRegistration? _) =>
                [Volatile.Read(ref _registration)]);

        A.CallTo(() => registry.TryGetRegistrationForStart(A<string>._, A<RtEntityId>._, out ignored!))
            .ReturnsLazily(() => Volatile.Read(ref _registration) != null)
            .AssignsOutAndRefParametersLazily((string _, RtEntityId _, PipelineRegistration? _) =>
                [Volatile.Read(ref _registration)]);

        var orchestrator = A.Fake<IEtlDataOrchestrator>();
        A.CallTo(() => orchestrator.ExecutePipelineAsync(A<NodeDefinitionRoot>._, A<IMeshEtlContext>._,
                A<IPipelineDebugger?>._, A<object?>._, A<IPipelineExecutionMode?>._))
            .ReturnsLazily((NodeDefinitionRoot definition, IMeshEtlContext _, IPipelineDebugger? _, object? _,
                IPipelineExecutionMode? _) => ExecuteAsync(definition));

        var contexts = A.Fake<IContextCreatorService>();
        A.CallTo(() => contexts.CreateEtlContext<IMeshEtlContext>(A<PipelineRegistration>._,
            A<ExecutePipelineOptions>._, A<Guid>._)).ReturnsLazily(() =>
        {
            var etlContext = A.Fake<IMeshEtlContext>();
            A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
            return Task.FromResult(etlContext);
        });

        var reporter = A.Fake<IPipelineExecutionReporter>();
        A.CallTo(() => reporter.ReportExecutionEndAsync(A<Guid>._, A<PipelineExecutionStatus>._, A<DateTime>._, A<int>._,
                A<string?>._, A<string?>._, A<PipelineExecutionFailureKind?>._))
            .Invokes(call => _reportedEnds.Enqueue((call.GetArgument<PipelineExecutionStatus>(1),
                call.GetArgument<string?>(4))));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddPipelineRunGuard();
        services.AddSingleton(registry);
        services.AddSingleton(orchestrator);
        services.AddSingleton(contexts);
        services.AddSingleton(reporter);
        _provider = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        _applicationStopping.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Configuration_IsScheduledAndContradictsAllowConcurrentExecution()
    {
        var resolver = _provider.GetRequiredService<PipelineRunPolicyResolver>();
        var configuration = Cron(PipelineRunBusyBehavior.Coalesce);

        Assert.Equal(PipelineRunMode.Coalesce, resolver.Resolve(configuration).Mode);
        configuration.AllowConcurrentExecution = true;
        Assert.Throws<PipelineExecutionException>(() => resolver.Resolve(configuration));
    }

    [Fact]
    public async Task Coalesce_SeveralTicksDuringAManualRun_OneRunAfterIt()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Coalesce));
        await StartManualRunAsync();

        for (var i = 0; i < 3; i++)
        {
            await Soon(TickAsync());
        }

        AssertNoErrorLogged();
        Assert.Single(_runs);
        _runs.First().End();
        await UntilRunningAsync(2);
        _runs.Last().End();
        await UntilAsync(() => !_reportedEnds.IsEmpty);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(1, _mostActive);
        Assert.Equal([PipelineExecutionStatus.Completed], _reportedEnds.Select(e => e.Status));
        AssertNothingSentBack();
    }

    [Fact]
    public async Task Reject_TickDuringARun_IsAcknowledgedAndVisibleAsAFailedRun()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Reject));
        await StartManualRunAsync();

        await Soon(TickAsync());

        AssertReportedAsNotStarted(PipelineRunRefusedException.ActiveErrorCode);
        Assert.Single(_runs);
        AssertNothingSentBack();
    }

    [Fact]
    public async Task Wait_TickIsAcknowledgedOnlyAfterItsRun()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        var tick = TickAsync();

        _runs.First().End();
        await UntilRunningAsync(2);
        Assert.False(tick.IsCompleted);

        _runs.Last().End();
        await Soon(tick);
        Assert.Equal(1, _mostActive);
    }

    [Fact]
    public async Task Wait_DeployedAgain_KeepsItsPlaceAndRunsOnceWithTheNewDefinition()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        var tick = TickAsync();

        // Does not wait for the waiting start.
        await Soon(UndeployAsync());
        Assert.True(tick.IsCompletedSuccessfully);
        var newDefinition = await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Single(_runs);

        _runs.First().End();
        await UntilRunningAsync(2);
        Assert.Same(newDefinition, _runs.Last().Definition);
        _runs.Last().End();
        await UntilAsync(() => !_reportedEnds.IsEmpty);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(2, _runs.Count);
        AssertNothingSentBack();
    }

    [Fact]
    public async Task Wait_DeployedAgain_NeitherOverlapsWithTheOldRunNorWithATickOfTheNewDeployment()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        _ = TickAsync();
        await Soon(UndeployAsync());
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));

        var next = TickAsync();
        for (var i = 1; i <= 3; i++)
        {
            await UntilRunningAsync(i);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(i, _runs.Count);
            _runs.Last().End();
        }

        await Soon(next);
        Assert.Equal(1, _mostActive);
    }

    [Fact]
    public async Task Wait_DeployedAgainWithoutTheTrigger_IsDroppedVisibly()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        _ = TickAsync();
        await Soon(UndeployAsync());

        Volatile.Write(ref _registration, Registration(new FromExecutePipelineCommandNodeConfiguration()));
        // In steps: the start looks again after a pause of the clock, which it may begin only after the first step.
        await UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(100));
            return !_reportedEnds.IsEmpty;
        });

        AssertReportedAsNotStarted(PipelineRunRefusedException.TriggerGoneErrorCode);
        _runs.First().End();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Wait_PipelineIsRemoved_IsDroppedVisibly()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        _ = TickAsync();
        await Soon(UndeployAsync());

        await UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(500));
            return !_reportedEnds.IsEmpty;
        });

        AssertReportedAsNotStarted(PipelineRunRefusedException.TriggerGoneErrorCode);
    }

    [Fact]
    public async Task Wait_DeployedAgain_LongestWaitIsNotReset()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        _ = TickAsync();
        _clock.Advance(MaxWait * 0.6);

        await Soon(UndeployAsync());
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        // The start takes notice of the new definition on another thread; it must not run into a clock that is ahead.
        await Task.Delay(300, TestContext.Current.CancellationToken);
        _clock.Advance(MaxWait * 0.3);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Empty(_reportedEnds);
        _clock.Advance(MaxWait * 0.1);

        await UntilAsync(() => !_reportedEnds.IsEmpty);
        AssertReportedAsNotStarted(PipelineRunRefusedException.WaitTimeoutErrorCode);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Wait_AdapterStops_TickIsBackInItsQueueBeforeItIsAcknowledged()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        var confirm = new TaskCompletionSource();
        var message = Tick();
        A.CallTo(() => _hub.SendAsync(QueueAddress, message, A<CancellationToken?>._))
            .Returns(Task.FromResult<Task>(confirm.Task));
        var tick = TickAsync(message);

        await _applicationStopping.CancelAsync();
        var stop = UndeployAsync();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(tick.IsCompleted);

        confirm.SetResult();
        await Soon(stop);
        Assert.True(tick.IsCompletedSuccessfully);
        Assert.Empty(_reportedEnds);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Wait_AdapterStopsAfterADeployment_KeptTickGoesBackToItsQueue()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        var message = Tick();
        var sent = new TaskCompletionSource();
        A.CallTo(() => _hub.SendAsync(QueueAddress, message, A<CancellationToken?>._))
            .Invokes(() => sent.SetResult()).Returns(Task.FromResult(Task.CompletedTask));
        _ = TickAsync(message);
        await Soon(UndeployAsync());
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));

        await _applicationStopping.CancelAsync();

        await Soon(sent.Task);
        Assert.Empty(_reportedEnds);
        _runs.First().End();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Wait_AdapterStopsAndTheBrokerRefusesTheTick_IsVisibleAsAFailedRun()
    {
        await DeployAsync(Cron(PipelineRunBusyBehavior.Wait));
        await StartManualRunAsync();
        A.CallTo(() => _hub.SendAsync(A<Uri>._, A<PipelineTriggerSchedule>._, A<CancellationToken?>._))
            .Returns(Task.FromResult(Task.FromException(new InvalidOperationException("refused"))));
        var tick = TickAsync();

        await _applicationStopping.CancelAsync();
        await Soon(UndeployAsync());

        Assert.True(tick.IsCompletedSuccessfully);
        AssertReportedAsNotStarted("could not be sent back");
    }

    private Uri QueueAddress => new($"queue:octo::bot::pipeline-trigger-{Tenant}-{_pipeline.RtId.ToString().ToLower()}");

    private static FromPipelineTriggerEventNodeConfiguration Cron(PipelineRunBusyBehavior whenBusy)
    {
        return new FromPipelineTriggerEventNodeConfiguration
        {
            Concurrency = new TriggerConcurrencyConfiguration
            {
                WhenBusy = whenBusy, MaxWait = whenBusy == PipelineRunBusyBehavior.Wait ? MaxWait : null
            }
        };
    }

    private static PipelineTriggerSchedule Tick()
    {
        return new PipelineTriggerSchedule(Tenant, Guid.NewGuid(), DateTime.UtcNow);
    }

    private Task TickAsync(PipelineTriggerSchedule? message = null)
    {
        return _handling = _consumer!(message ?? Tick(), RoutedEventDeliveryContext.None);
    }

    /// <summary>
    ///     A run from another trigger of the pipeline, without the setting.
    /// </summary>
    private async Task StartManualRunAsync()
    {
        await Context(new FromExecutePipelineCommandNodeConfiguration())
            .StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));
        await UntilRunningAsync(1);
    }

    /// <summary>
    ///     As the registry does it: the triggers start first, then the registration is published.
    /// </summary>
    private async Task<NodeDefinitionRoot> DeployAsync(FromPipelineTriggerEventNodeConfiguration configuration)
    {
        var context = Context(configuration);
        var node = new FromPipelineTriggerEventNode(_control, _hub,
            _provider.GetRequiredService<PipelineRunPolicyResolver>(), _provider.GetRequiredService<IPipelineRunStarter>(),
            _lifetime);
        await node.StartAsync(context);
        _trigger = (node, context);
        var registration = Registration(configuration);
        Volatile.Write(ref _registration, registration);
        // A start that found the registry empty looks again after a pause of the clock.
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromMilliseconds(100));
        return registration.NodeDefinitionRoot;
    }

    /// <summary>
    ///     As the registry does it: the registration goes first, then the triggers stop.
    /// </summary>
    private async Task UndeployAsync()
    {
        var registration = Interlocked.Exchange(ref _registration, null);
        await registration!.StopTriggerPipelineNodesAsync();
        await _trigger!.Value.Node.StopAsync(_trigger.Value.Context);
    }

    private PipelineRegistration Registration(TriggerNodeConfiguration trigger)
    {
        return new PipelineRegistration(Tenant, OctoObjectId.GenerateNewId(), _pipeline, false,
            new NodeDefinitionRoot { Triggers = [trigger], Transformations = new List<NodeConfiguration>() },
            A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
    }

    private MeshAdapterTriggerContext Context(TriggerNodeConfiguration configuration)
    {
        var nodeContext = configuration is FromPipelineTriggerEventNodeConfiguration ? _nodeContext : A.Fake<INodeContext>();
        A.CallTo(() => nodeContext.GetNodeConfiguration<ITriggerNodeConfiguration>()).Returns(configuration);
        if (configuration is FromPipelineTriggerEventNodeConfiguration cron)
        {
            A.CallTo(() => nodeContext.GetNodeConfiguration<FromPipelineTriggerEventNodeConfiguration>()).Returns(cron);
        }

        return new MeshAdapterTriggerContext(_provider, Tenant, OctoObjectId.GenerateNewId(), _pipeline, nodeContext,
            A.Fake<IGlobalConfiguration>());
    }

    private async Task<object?> ExecuteAsync(NodeDefinitionRoot definition)
    {
        var run = new Run(definition);
        var active = Interlocked.Increment(ref _active);
        InterlockedMax(active);
        _runs.Enqueue(run);
        try
        {
            return await run.Completion;
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private void InterlockedMax(int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref _mostActive)))
        {
            Interlocked.CompareExchange(ref _mostActive, value, current);
        }
    }

    private void AssertReportedAsNotStarted(string expected)
    {
        var (status, error) = Assert.Single(_reportedEnds);
        Assert.Equal(PipelineExecutionStatus.Failed, status);
        Assert.Contains(expected, error);
    }

    private void AssertNoErrorLogged()
    {
        A.CallTo(_nodeContext).Where(call => call.Method.Name == nameof(INodeContext.Error)).MustNotHaveHappened();
    }

    private void AssertNothingSentBack()
    {
        A.CallTo(_hub).MustNotHaveHappened();
    }

    private Task UntilRunningAsync(int count)
    {
        return UntilAsync(() => _runs.Count >= count);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    private static Task Soon(Task task)
    {
        return task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private sealed class Run(NodeDefinitionRoot definition)
    {
        private readonly TaskCompletionSource<object?> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NodeDefinitionRoot Definition { get; } = definition;

        public Task<object?> Completion => _end.Task;

        public void End() => _end.TrySetResult(null);
    }
}
