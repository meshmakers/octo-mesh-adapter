using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Loads;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Leasing;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     A run only reports a result that it wrote itself, otherwise none. The runs go through the real context
///     creator and orchestrator and share one registration; a leased run is read by the work item instead of the trigger context.
/// </summary>
public class PipelineExecutionResultPerRunTests : IAsyncDisposable
{
    private const string TenantId = "test-tenant";
    private const string OtherTenantId = "other-tenant";

    private readonly RunGate _gate = new();
    private readonly ConcurrentDictionary<Guid, (PipelineExecutionStatus Status, string? OutputData)> _reported = new();
    private readonly ConcurrentDictionary<(string, RtEntityId), PipelineRegistration> _registrations = new();
    private readonly RtEntityId _pipelineRtEntityId = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private readonly ServiceProvider _provider;

    public PipelineExecutionResultPerRunTests()
    {
        var reporter = A.Fake<IPipelineExecutionReporter>();
        A.CallTo(() => reporter.ReportExecutionEndAsync(A<Guid>._, A<PipelineExecutionStatus>._, A<DateTime>._,
                A<int>._, A<string?>._, A<string?>._, A<PipelineExecutionFailureKind?>._))
            .Invokes(call => Assert.True(_reported.TryAdd(call.GetArgument<Guid>(0),
                (call.GetArgument<PipelineExecutionStatus>(1), call.GetArgument<string?>(5)))));

        var registry = A.Fake<IPipelineRegistryService>();
        PipelineRegistration? ignored = null;
        A.CallTo(() => registry.TryGetPipelineRegistration(A<string>._!, A<RtEntityId>._, out ignored!))
            .WithAnyArguments()
            .ReturnsLazily(call => _registrations.ContainsKey((call.GetArgument<string>(0)!, call.GetArgument<RtEntityId>(1)!)))
            .AssignsOutAndRefParametersLazily(call =>
                [_registrations.GetValueOrDefault((call.GetArgument<string>(0)!, call.GetArgument<RtEntityId>(1)!))]);

        A.CallTo(() => registry.RegisterPipelinesAsync(A<string>._!, A<ICollection<PipelineConfigurationDto>>._,
            A<List<DeploymentUpdateErrorMessageDto>>._)).Returns(true);

        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.FindTenantRepositoryAsync(A<string>._!))
            .ReturnsLazily(() => Task.FromResult(A.Fake<ITenantRepository>()));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline().RegisterEtlContext<IMeshEtlContext>().RegisterNode<RunGateNode>();
        services.AddSingleton(_gate);
        services.AddSingleton(registry);
        services.AddSingleton(reporter);
        services.AddSingleton(A.Fake<ICkCacheService>());
        services.AddSingleton(systemContext);
        services.AddSingleton(A.Fake<IServiceAccountTokenService>());
        services.AddSingleton<IContextCreatorService, MeshContextCreatorService>();
        _provider = services.BuildServiceProvider();

        Deploy(TenantId);
    }

    public ValueTask DisposeAsync()
    {
        return _provider.DisposeAsync();
    }

    private void Deploy(string tenantId)
    {
        _registrations[(tenantId, _pipelineRtEntityId)] = new PipelineRegistration(tenantId,
            OctoObjectId.GenerateNewId(), _pipelineRtEntityId, false,
            new NodeDefinitionRoot
            {
                Triggers =
                [
                    new FromExecutePipelineCommandNodeConfiguration { CallerBinding = CallerBindingMode.AnonymousAllowed }
                ],
                Transformations = new List<NodeConfiguration>
                {
                    new FailNodeConfiguration { Message = "before", ConditionPath = "$.failBefore" },
                    new IfNodeConfiguration
                    {
                        Path = "$.branch", Operator = CompareOperator.NotEqual, Value = "without-result",
                        Transformations = [new SetPipelineExecutionResultNodeConfiguration { Path = "$.marker" }]
                    },
                    new RunGateNodeConfiguration(),
                    new FailNodeConfiguration { Message = "after", ConditionPath = "$.failAfter" }
                }
            }, A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
    }

    private MeshAdapterTriggerContext Trigger(string tenantId = TenantId)
    {
        return new MeshAdapterTriggerContext(_provider, tenantId, OctoObjectId.GenerateNewId(), _pipelineRtEntityId,
            A.Fake<INodeContext>(), A.Fake<IGlobalConfiguration>());
    }

    private static ExecutePipelineOptions MethodCall()
    {
        return new ExecutePipelineOptions(DateTime.UtcNow)
        {
            TriggerType = PipelineTriggerType.Manual,
            MethodInvocation = new ExecutePipelineMethodInvocation
                { MethodId = "Test-1/Account-1/Create", InvocationId = Guid.NewGuid() }
        };
    }

    private static Task<Guid> StartAsync(ITriggerContext trigger, string input, ExecutePipelineOptions? options = null)
    {
        return trigger.StartExecutePipelineAsync(options ?? new ExecutePipelineOptions(DateTime.UtcNow),
            JsonNode.Parse(input));
    }

    private async Task<(PipelineExecutionStatus Status, string? OutputData)> EndAsync(ITriggerContext trigger,
        Guid executionId)
    {
        try
        {
            await trigger.EndExecutePipelineAsync(executionId);
        }
        catch (PipelineFailedOnPurposeException)
        {
            // the report carries the status
        }

        return _reported[executionId];
    }

    private async Task<(PipelineExecutionStatus Status, string? OutputData)> RunAsync(ITriggerContext trigger,
        string input, ExecutePipelineOptions? options = null)
    {
        return await EndAsync(trigger, await StartAsync(trigger, input, options));
    }

    [Theory]
    [InlineData("""{"marker":"B","failBefore":true}""", PipelineExecutionStatus.Failed)]
    [InlineData("""{"marker":"B","branch":"without-result"}""", PipelineExecutionStatus.Completed)]
    [InlineData("""{"marker":null}""", PipelineExecutionStatus.Completed)]
    [InlineData("""{}""", PipelineExecutionStatus.Completed)]
    public async Task ARunWithoutAResult_AfterARunWithOne_ReportsNone(string secondInput, PipelineExecutionStatus status)
    {
        var trigger = Trigger();

        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await RunAsync(trigger, """{"marker":"A"}"""));
        Assert.Equal((status, null), await RunAsync(trigger, secondInput));
    }

    [Fact]
    public async Task AResultSetBeforeFail_IsReported_ButNotByTheNextRun()
    {
        var trigger = Trigger();

        Assert.Equal((PipelineExecutionStatus.Failed, "\"A\""),
            await RunAsync(trigger, """{"marker":"A","failAfter":true}"""));
        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(trigger, "{}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoRunsAtTheSameTime_EachReportsItsOwnResult(bool methodCalls)
    {
        var (first, second) = (Trigger(), Trigger());
        _gate.Close();

        var a = await StartAsync(first, """{"marker":"A"}""", methodCalls ? MethodCall() : null);
        var b = await StartAsync(second, """{"marker":"B"}""", methodCalls ? MethodCall() : null);
        await _gate.WaitForRunsAsync(2);
        _gate.Open();

        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await EndAsync(first, a));
        Assert.Equal((PipelineExecutionStatus.Completed, "\"B\""), await EndAsync(second, b));
    }

    [Fact]
    public async Task TwoRunsAtTheSameTime_TheOneWithoutAResult_ReportsNone()
    {
        var trigger = Trigger();
        _gate.Close();

        var a = await StartAsync(trigger, """{"marker":"A"}""");
        var b = await StartAsync(trigger, "{}");
        await _gate.WaitForRunsAsync(2);
        _gate.Open();

        Assert.Equal((PipelineExecutionStatus.Completed, null), await EndAsync(trigger, b));
        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await EndAsync(trigger, a));
    }

    [Fact]
    public async Task MethodCallsOneAfterTheOther_TheSecondWithoutAResult_ReportsNone()
    {
        var trigger = Trigger();

        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""),
            await RunAsync(trigger, """{"marker":"A"}""", MethodCall()));
        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(trigger, "{}", MethodCall()));
    }

    [Theory]
    [InlineData(PipelineTriggerType.Event)]
    [InlineData(PipelineTriggerType.Scheduled)]
    [InlineData(PipelineTriggerType.Startup)]
    public async Task AResultOfAnotherTrigger_IsNotReportedByAManualRun(PipelineTriggerType firstTrigger)
    {
        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await RunAsync(Trigger(), """{"marker":"A"}""",
            new ExecutePipelineOptions(DateTime.UtcNow) { TriggerType = firstTrigger }));

        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(Trigger(), "{}",
            new ExecutePipelineOptions(DateTime.UtcNow) { TriggerType = PipelineTriggerType.Manual }));
    }

    [Fact]
    public async Task TwoTenantsWithTheSamePipelineId_NeverSeeEachOthersResult()
    {
        Deploy(OtherTenantId);
        var (own, other) = (Trigger(), Trigger(OtherTenantId));
        _gate.Close();

        var a = await StartAsync(own, """{"marker":"A"}""");
        var b = await StartAsync(other, """{"marker":"B"}""");
        await _gate.WaitForRunsAsync(2);
        _gate.Open();

        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await EndAsync(own, a));
        Assert.Equal((PipelineExecutionStatus.Completed, "\"B\""), await EndAsync(other, b));
        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(own, "{}"));
        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(other, "{}"));
    }

    [Fact]
    public async Task ARedeployDuringARun_TheOldRunReportsItsOwnResult_TheNewRegistrationNeverSeesIt()
    {
        var trigger = Trigger();
        _gate.Close();
        var old = await StartAsync(trigger, """{"marker":"A"}""");
        await _gate.WaitForRunsAsync(1);

        Deploy(TenantId);
        _gate.Open();

        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(trigger, "{}"));
        Assert.Equal((PipelineExecutionStatus.Completed, "\"A\""), await EndAsync(trigger, old));
        Assert.Equal((PipelineExecutionStatus.Completed, null), await RunAsync(trigger, "{}"));
    }

    [Theory]
    [InlineData("""{"marker":"B","failBefore":true}""", false)]
    [InlineData("""{"marker":"B","branch":"without-result"}""", true)]
    [InlineData("""{"marker":null}""", true)]
    public async Task ALeaseWithoutAResult_AfterALeaseWithOne_ReturnsNone(string secondInput, bool success)
    {
        var first = await LeaseAsync("""{"marker":"A"}""");
        var second = await LeaseAsync(secondInput);

        Assert.Equal((true, "\"A\""), (first.Success, first.OutputData));
        Assert.Equal((success, null), (second.Success, second.OutputData));
    }

    [Fact]
    public async Task ALeaseThatSetsAResultBeforeFail_ReturnsIt()
    {
        var outcome = await LeaseAsync("""{"marker":"A","failAfter":true}""");

        Assert.Equal((false, "\"A\""), (outcome.Success, outcome.OutputData));
    }

    private Task<LeaseWorkOutcome> LeaseAsync(string input)
    {
        var scope = A.Fake<IAdapterTenantScope>();
        A.CallTo(() => scope.TenantId).Returns(TenantId);
        var workItem = new LeasedPipelineWorkItem(_provider, scope,
            _provider.GetRequiredService<IPipelineRegistryService>(),
            _provider.GetRequiredService<IContextCreatorService>(),
            _provider.GetRequiredService<IEtlDataOrchestrator>(),
            _provider.GetRequiredService<ILogger<LeasedPipelineWorkItem>>());

        return workItem.RunAsync(new LeaseDto
        {
            LeaseId = Guid.NewGuid().ToString("N"),
            TenantId = TenantId,
            ExecutionId = Guid.NewGuid().ToString(),
            PipelineRtId = _pipelineRtEntityId.RtId.ToString(),
            PipelineInput = input,
            Pipeline = new PipelineConfigurationDto(OctoObjectId.GenerateNewId(), _pipelineRtEntityId,
                isDebuggingEnabled: false, nodeConfiguration: "{}", configurations: [])
        }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TheSharedProperties_StillOutliveARun_AndNeverHoldAResult()
    {
        var shared = _registrations[(TenantId, _pipelineRtEntityId)].Dictionary;
        shared["mail-limit"] = "kept";

        await RunAsync(Trigger(), """{"marker":"A"}""");

        Assert.Equal(["mail-limit"], shared.Keys);
    }
}

/// <summary>
///     Holds runs behind the result node until the test lets them go on.
/// </summary>
internal sealed class RunGate
{
    private readonly SemaphoreSlim _arrived = new(0);
    private TaskCompletionSource _open = Opened();

    private static TaskCompletionSource Opened()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public void Close()
    {
        _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Open()
    {
        _open.SetResult();
    }

    public Task PassAsync()
    {
        var open = _open.Task;
        _arrived.Release();
        return open;
    }

    public async Task WaitForRunsAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(await _arrived.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
                "the run did not reach the gate");
        }
    }
}

[NodeName("RunGate", 1)]
internal record RunGateNodeConfiguration : NodeConfiguration;

[NodeConfiguration(typeof(RunGateNodeConfiguration))]
internal class RunGateNode(NodeDelegate next, RunGate gate) : IPipelineNode
{
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        await gate.PassAsync();
        await next(dataContext, nodeContext);
    }
}
