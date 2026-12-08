using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Leasing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Leasing;

/// <summary>
///     AB#8037 — a leased pipeline that fails on a write the database did not acknowledge returns
///     <see cref="PipelineExecutionFailureKind.OutcomeUnknown" /> on its outcome, so the release carries it to the
///     controller (<see cref="LeaseResultDto.FailureKind" />) and a pipeline method answers <c>METHOD_OUTCOME_UNKNOWN</c>.
/// </summary>
public class LeasedPipelineWorkItemFailureKindTests
{
    private const string TenantId = "borrower";

    private readonly IEtlDataOrchestrator _orchestrator = A.Fake<IEtlDataOrchestrator>();
    private readonly LeasedPipelineWorkItem _sut;
    private readonly PipelineConfigurationDto _pipeline;

    private readonly CapturingLogger _logger = new();

    public LeasedPipelineWorkItemFailureKindTests()
    {
        var pipelineRtEntityId = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
        _pipeline = new PipelineConfigurationDto(OctoObjectId.GenerateNewId(), pipelineRtEntityId,
            isDebuggingEnabled: false, nodeConfiguration: "{}", configurations: []);

        var registration = new PipelineRegistration(TenantId, OctoObjectId.GenerateNewId(), pipelineRtEntityId, false,
            new NodeDefinitionRoot
            {
                Triggers = [new FromExecutePipelineCommandNodeConfiguration { CallerBinding = CallerBindingMode.AnonymousAllowed }],
                Transformations = new List<NodeConfiguration>()
            }, A.Fake<IGlobalConfiguration>(),
            new Dictionary<string, object?>());

        var registry = A.Fake<IPipelineRegistryService>();
        A.CallTo(() => registry.RegisterPipelinesAsync(TenantId, A<ICollection<PipelineConfigurationDto>>._,
                A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);
        PipelineRegistration? outRegistration = registration;
        A.CallTo(() => registry.TryGetPipelineRegistration(TenantId, pipelineRtEntityId, out outRegistration!))
            .Returns(true);

        var scope = A.Fake<IAdapterTenantScope>();
        A.CallTo(() => scope.TenantId).Returns(TenantId);

        var etlContext = A.Fake<IMeshEtlContext>();
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        var contextCreator = A.Fake<IContextCreatorService>();
        A.CallTo(() => contextCreator.CreateEtlContext<IMeshEtlContext>(A<PipelineRegistration>._,
                A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));

        _sut = new LeasedPipelineWorkItem(new ServiceCollection().BuildServiceProvider(), scope, registry,
            contextCreator, _orchestrator, _logger);
    }

    private LeaseDto ALease(ExecutePipelineCaller? caller = null) => new()
    {
        Caller = caller,
        LeaseId = "lease-1",
        TenantId = TenantId,
        ExecutionId = Guid.NewGuid().ToString(),
        PipelineRtId = _pipeline.PipelineRtEntityId.RtId.ToString(),
        Pipeline = _pipeline
    };

    [Fact]
    public async Task APipelineThatFailsOnAnUnacknowledgedWrite_ReturnsOutcomeUnknown()
    {
        A.CallTo(() => _orchestrator.ExecutePipelineAsync(A<NodeDefinitionRoot>._, A<IMeshEtlContext>._,
                A<IPipelineDebugger?>._, A<object?>._, A<IPipelineExecutionMode?>._))
            .ThrowsAsync(new InvalidOperationException("Database operation 'ApplyChangesAsync' failed.",
                new MongoDB.Driver.FakeWriteConcernFaultException()));

        var outcome = await _sut.RunAsync(ALease(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal(PipelineExecutionFailureKind.OutcomeUnknown, outcome.FailureKind);
        // the message stays free text for people; the kind is the contract
        Assert.Equal("Database operation 'ApplyChangesAsync' failed.", outcome.StatusMessage);
    }

    [Fact]
    public async Task ALeaseWithAnInvokerButNoToken_LogsTheClient_NeverTheInvokersSubject()
    {
        // AB#10636: the line about a leased run without a delegation token names the client, not the sub.
        const string subject = "6600000000000000000000ab";
        var lease = ALease(new ExecutePipelineCaller
            { SubjectId = subject, TenantId = TenantId, Name = "U", Roles = ["Admin"], TrustLevel = 2 });

        await _sut.RunAsync(lease, CancellationToken.None);

        Assert.Contains(_logger.Lines, l => l.Contains("without a delegation token", StringComparison.Ordinal)
                                            && l.Contains("client 'none'", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Lines, l => l.Contains(subject, StringComparison.Ordinal));
    }

    [Fact]
    public async Task APipelineThatFailsOrdinarily_ReturnsFailed()
    {
        A.CallTo(() => _orchestrator.ExecutePipelineAsync(A<NodeDefinitionRoot>._, A<IMeshEtlContext>._,
                A<IPipelineDebugger?>._, A<object?>._, A<IPipelineExecutionMode?>._))
            .ThrowsAsync(new InvalidOperationException("duplicate key"));

        var outcome = await _sut.RunAsync(ALease(), CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal(PipelineExecutionFailureKind.Failed, outcome.FailureKind);
    }

    private sealed class CapturingLogger : ILogger<LeasedPipelineWorkItem>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception));
    }
}
