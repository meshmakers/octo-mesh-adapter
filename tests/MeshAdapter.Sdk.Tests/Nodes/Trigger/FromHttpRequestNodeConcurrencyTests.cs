using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Services.HttpRequests;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
///     The <c>concurrency</c> setting on <c>FromHttpRequest@1</c> (AB#11359). Version 2 is tested in octo-communication-sdk.
/// </summary>
public class FromHttpRequestNodeConcurrencyTests
{
    private const string TenantId = "tenant";

    private readonly ITriggerContext _triggerContext = A.Fake<ITriggerContext>();
    private ExecutePipelineOptions? _options;

    [Fact]
    public async Task StartIsRefused_AnswersConflictWithTheActiveRun()
    {
        var (refusal, active) = await RefuseAsync();
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._)).ThrowsAsync(refusal);

        var (status, body) = await CallAsync();

        Assert.Equal(StatusCodes.Status409Conflict, status);
        Assert.Equal(PipelineRunRefusedException.ActiveErrorCode, body["errorCode"]!.GetValue<string>());
        Assert.Equal(active.ToString(), body["activeExecutionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnotherFailure_StaysAnInternalServerError()
    {
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .ThrowsAsync(new PipelineExecutionException("broken"));

        var (status, body) = await CallAsync();

        Assert.Equal(StatusCodes.Status500InternalServerError, status);
        Assert.Equal("broken", body["errorMessage"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/ROUTE", HttpMethod.Post, true)]
    [InlineData("/route", HttpMethod.Get, false)]
    [InlineData("/other", HttpMethod.Post, false)]
    public async Task WaitingCall_KeepsItsPlaceOnlyOnTheSameRoute(string path, HttpMethod method, bool expected)
    {
        using var gone = new CancellationTokenSource();
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes(call => _options = call.GetArgument<ExecutePipelineOptions>(0))
            .Returns(Task.FromResult<object?>(null));

        await CallAsync(gone);

        Assert.True(_options!.RefusalIsAnswered);
        Assert.Equal(gone.Token, _options.StartCancellation);
        Assert.Equal(expected,
            _options.IsSameTrigger!(new FromHttpRequestNodeConfiguration { Path = path, Method = method }));
        Assert.False(_options.IsSameTrigger(new FromPipelineTriggerEventNodeConfiguration()));
    }

    private async Task<(int Status, JsonNode Body)> CallAsync(CancellationTokenSource? caller = null)
    {
        var routes = MeshHttpTrigger.CreateRouteService(
            Options.Create(new AdapterOptions { DedicatedTenantId = TenantId }),
            Options.Create(new MeshAdapterConfiguration()), new RecordingAdapterEventService());
        var nodeContext = A.Fake<INodeContext>();
        A.CallTo(() => _triggerContext.NodeContext).Returns(nodeContext);
        A.CallTo(() => nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration>())
            .Returns(new FromHttpRequestNodeConfiguration { Path = "/route", Method = HttpMethod.Post });
        await new FromHttpRequestNode(NullLogger<FromHttpRequestNode>.Instance, routes).StartAsync(_triggerContext);

        var context = new DefaultHttpContext { RequestAborted = caller?.Token ?? CancellationToken.None };
        context.Request.Method = "POST";
        context.Request.Path = $"/{TenantId}/route";
        using var body = new MemoryStream();
        context.Response.Body = body;
        Assert.True(await routes.SendRequestAsync(context));
        return (context.Response.StatusCode,
            body.Length == 0 ? new JsonObject() : JsonNode.Parse(Encoding.UTF8.GetString(body.ToArray()))!);
    }

    /// <summary>
    ///     A refusal as the guard creates it, and the run that is in the way.
    /// </summary>
    private static async Task<(PipelineRunRefusedException Refusal, Guid ActiveRun)> RefuseAsync()
    {
        await using var provider = new ServiceCollection().AddLogging().AddPipelineRunGuard().BuildServiceProvider();
        var guard = provider.GetRequiredService<IPipelineRunGuard>();
        var request = new PipelineRunRequest(TenantId,
            new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), Guid.NewGuid(),
            new PipelineRunPolicy(PipelineRunMode.Reject));
        using var slot = await guard.AcquireAsync(request);
        var refusal = await Assert.ThrowsAsync<PipelineRunRefusedException>(() =>
            guard.AcquireAsync(request with { PipelineExecutionId = Guid.NewGuid() }));
        return (refusal, request.PipelineExecutionId);
    }
}
