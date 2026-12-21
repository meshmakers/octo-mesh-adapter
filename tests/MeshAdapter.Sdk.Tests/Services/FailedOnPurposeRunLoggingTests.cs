using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using MeshAdapter.Sdk.Tests.Services.HttpRequests;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Extracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Loads;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Leasing;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     A run a Fail@1 node ends on purpose is an expected outcome: the adapter logs one warning line with node path
///     and message and nothing at error level, on every path that runs a pipeline here.
/// </summary>
public class FailedOnPurposeRunLoggingTests
{
    private const string TenantId = "test-tenant";
    private const string FailMessage = "no gap requests sent";
    private const string FailCode = "GAP_SEND_FAILED";
    private const string ReportedMessage = FailCode + ": " + FailMessage;
    private const string OutputBeforeFail = "{\"sent\":0}";
    private const string FailNodePath = "PipelineExecution/Fail@1";

    private readonly RecordingLoggerProvider _logs = new();
    private readonly IPipelineExecutionReporter _reporter = A.Fake<IPipelineExecutionReporter>();
    private readonly RecordingAdapterEventService _events = new();
    private readonly IPipelineRegistryService _registry = A.Fake<IPipelineRegistryService>();
    private readonly IContextCreatorService _contextCreator = A.Fake<IContextCreatorService>();
    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly RtEntityId _pipelineRtEntityId = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
    private readonly OctoObjectId _dataFlowRtId = OctoObjectId.GenerateNewId();
    private readonly ServiceProvider _provider;

    public FailedOnPurposeRunLoggingTests()
    {
        A.CallTo(() => _etlContext.Properties).Returns(new Dictionary<string, object?>());
        A.CallTo(() => _etlContext.TenantId).Returns(TenantId);

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        services.AddDataPipeline().RegisterEtlContext<IMeshEtlContext>();
        services.AddSingleton(_registry);
        services.AddSingleton(_contextCreator);
        services.AddSingleton(_reporter);
        _provider = services.BuildServiceProvider();

        RegisterPipeline(FailingPipeline());
        A.CallTo(() => _registry.RegisterPipelinesAsync(TenantId, A<ICollection<PipelineConfigurationDto>>._,
                A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);
        A.CallTo(() => _contextCreator.CreateEtlContext<IMeshEtlContext>(A<PipelineRegistration>._,
                A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(_etlContext));
    }

    private void RegisterPipeline(NodeDefinitionRoot pipeline)
    {
        var registration = new PipelineRegistration(TenantId, _dataFlowRtId, _pipelineRtEntityId, false,
            pipeline, A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
        PipelineRegistration? found = registration;
        A.CallTo(() => _registry.TryGetPipelineRegistration(TenantId, _pipelineRtEntityId, out found!))
            .Returns(true);
    }

    private static NodeDefinitionRoot BrokenPipeline()
    {
        return new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration>
            {
                new FailNodeConfiguration { Message = FailMessage, MessagePath = "$.reason" }
            }
        };
    }

    private static NodeDefinitionRoot FailingPipeline()
    {
        return new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration>
            {
                new SetJsonNodeConfiguration { TargetPath = "$.summary", JsonString = OutputBeforeFail },
                new SetPipelineExecutionResultNodeConfiguration { Path = "$.summary" },
                new FailNodeConfiguration { Message = FailMessage, Code = FailCode },
                new SetPipelineExecutionResultNodeConfiguration { Path = "$" }
            }
        };
    }

    private MeshAdapterTriggerContext TriggerContext(INodeContext? triggerNodeContext = null)
    {
        return new MeshAdapterTriggerContext(_provider, TenantId, _dataFlowRtId, _pipelineRtEntityId,
            triggerNodeContext ?? A.Fake<INodeContext>(), A.Fake<IGlobalConfiguration>());
    }

    [Fact]
    public async Task TriggerContext_ReportsTheRunFailedWithTheMessage_AndLogsOneWarningAndNoError()
    {
        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(() =>
            TriggerContext().ExecuteAsync(new ExecutePipelineOptions(DateTime.UtcNow), new JsonObject()));

        Assert.Equal(ReportedMessage, failure.Message);
        Assert.Equal(FailNodePath, failure.NodePath);
        A.CallTo(() => _reporter.ReportExecutionEndAsync(A<Guid>._, PipelineExecutionStatus.Failed, A<DateTime>._,
                A<int>._, ReportedMessage, OutputBeforeFail, PipelineExecutionFailureKind.Failed))
            .MustHaveHappenedOnceExactly();
        AssertOneWarningWithNodePathAndMessage();
    }

    [Fact]
    public async Task TriggerContext_AnOrdinaryFailure_IsStillLoggedAsAnErrorWithItsException()
    {
        RegisterPipeline(BrokenPipeline());

        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            TriggerContext().ExecuteAsync(new ExecutePipelineOptions(DateTime.UtcNow), new JsonObject()));

        Assert.IsNotType<PipelineFailedOnPurposeException>(failure);
        AssertTheFailureIsLoggedAsAnErrorWithItsException();
    }

    [Fact]
    public async Task HttpRoute_AnOrdinaryFailure_IsStillLoggedAsAnErrorWithItsException()
    {
        RegisterPipeline(BrokenPipeline());

        var (statusCode, _) = await SendHttpRequestAsync();

        Assert.Equal(StatusCodes.Status500InternalServerError, statusCode);
        AssertTheFailureIsLoggedAsAnErrorWithItsException();
    }

    [Fact]
    public async Task HttpRoute_AnswersWithTheMessage_AndLogsOneWarningAndNoError()
    {
        var (statusCode, response) = await SendHttpRequestAsync();

        Assert.Equal(StatusCodes.Status500InternalServerError, statusCode);
        Assert.Equal(ReportedMessage, response["errorMessage"]!.GetValue<string>());
        AssertOneWarningWithNodePathAndMessage();
    }

    private async Task<(int StatusCode, JsonNode Response)> SendHttpRequestAsync()
    {
        var httpRequestService = MeshHttpTrigger.CreateRouteService(
            Microsoft.Extensions.Options.Options.Create(new AdapterOptions { DedicatedTenantId = TenantId }),
            Microsoft.Extensions.Options.Options.Create(new MeshAdapterConfiguration()),
            _events, _logs.CreateLogger<IdentityTokenCallerCheck>(), _logs.CreateLogger<HttpRouteService>());
        var triggerNodeContext = A.Fake<INodeContext>();
        A.CallTo(() => triggerNodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>())
            .Returns(new FromHttpRequestNodeConfiguration2
                { Path = "/gaps", Method = HttpMethod.Post, AllowAnonymous = true });
        var triggerContext = TriggerContext(triggerNodeContext);
        var node = MeshHttpTrigger.CreateFromHttpRequestNode2(httpRequestService, _events,
            A.Fake<IHttpTriggerDryRunEndpoints>(), _logs);
        await node.StartAsync(triggerContext);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = $"/{TenantId}/gaps";
        httpContext.Request.ContentType = "application/json";
        var requestBytes = Encoding.UTF8.GetBytes("{}");
        httpContext.Request.Body = new MemoryStream(requestBytes);
        httpContext.Request.ContentLength = requestBytes.Length;
        var responseBody = new MemoryStream();
        httpContext.Response.Body = responseBody;

        Assert.True(await httpRequestService.SendRequestAsync(httpContext));
        await node.StopAsync(triggerContext);

        var response = JsonNode.Parse(Encoding.UTF8.GetString(responseBody.ToArray()))!;
        return (httpContext.Response.StatusCode, response);
    }

    [Fact]
    public async Task LeasedRun_ReturnsFailedWithTheMessage_AndLogsOneWarningAndNoError()
    {
        var outcome = await RunLeasedAsync();

        Assert.False(outcome.Success);
        Assert.Equal(PipelineExecutionFailureKind.Failed, outcome.FailureKind);
        Assert.Equal(ReportedMessage, outcome.StatusMessage);
        AssertOneWarningWithNodePathAndMessage();
    }

    [Fact]
    public async Task LeasedRun_KeepsTheOutputDataSetBeforeFail()
    {
        var outcome = await RunLeasedAsync();

        Assert.False(outcome.Success);
        Assert.Equal(OutputBeforeFail, outcome.OutputData);
    }

    [Fact]
    public async Task LeasedRun_AnOrdinaryFailure_IsStillLoggedAsAnErrorWithItsException()
    {
        RegisterPipeline(BrokenPipeline());

        var outcome = await RunLeasedAsync();

        Assert.False(outcome.Success);
        AssertTheFailureIsLoggedAsAnErrorWithItsException();
    }

    private async Task<LeaseWorkOutcome> RunLeasedAsync()
    {
        var scope = A.Fake<IAdapterTenantScope>();
        A.CallTo(() => scope.TenantId).Returns(TenantId);
        var workItem = new LeasedPipelineWorkItem(_provider, scope, _registry, _contextCreator,
            _provider.GetRequiredService<IEtlDataOrchestrator>(), _logs.CreateLogger<LeasedPipelineWorkItem>());
        var pipeline = new PipelineConfigurationDto(_dataFlowRtId, _pipelineRtEntityId, isDebuggingEnabled: false,
            nodeConfiguration: "{}", configurations: []);

        return await workItem.RunAsync(new LeaseDto
        {
            LeaseId = "lease-1",
            TenantId = TenantId,
            ExecutionId = Guid.NewGuid().ToString(),
            PipelineRtId = _pipelineRtEntityId.RtId.ToString(),
            Pipeline = pipeline
        }, CancellationToken.None);
    }

    private void AssertOneWarningWithNodePathAndMessage()
    {
        var entries = _logs.Entries;
        var failWarning = Assert.Single(entries,
            entry => entry.Level == LogLevel.Warning && entry.Message.Contains(ReportedMessage));
        Assert.Null(failWarning.Exception);
        Assert.Contains(FailNodePath, failWarning.Message);
        Assert.DoesNotContain(entries, entry => entry.Level >= LogLevel.Error);
    }

    private void AssertTheFailureIsLoggedAsAnErrorWithItsException()
    {
        var errorEntries = _logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ToList();
        Assert.NotEmpty(errorEntries);
        Assert.All(errorEntries, errorEntry => Assert.NotNull(errorEntry.Exception));
        Assert.DoesNotContain(_logs.Entries, entry => entry.Level == LogLevel.Warning &&
                                                       entry.Message.Contains("failed by node"));
    }
}
