using System.Text.Json;
using FakeItEasy;
using GraphQL;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants.Methods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     AB#9563: the hand-written client of <c>System.Communication/Pipeline.Deploy-1</c> that <c>DeployPipeline@1</c> uses
///     once the adapter knows its asset repository, its factory (the per-adapter switch) and the startup line.
/// </summary>
public class PipelineDeployMethodClientTests
{
    private const string PipelineRtId = "67d4a2f0b2e4d8c3a1f000b1";
    private const string AdapterRtId = "670000000000000000000002";
    private const string Definition = "triggers: []";

    private readonly ITenantClient _tenant = A.Fake<ITenantClient>();
    private readonly List<GraphQLRequest> _requests = [];

    [Fact]
    public void TheDocumentIsTheOneTheGeneratorWritesForPipelineDeploy1()
    {
        // MethodClientCodeGenerator (octo-sdk): operation = PascalCase(type) + method class name, field under
        // runtime.<camelCase(type)>s, input type <Type><Method>MethodInput (optional: both parameters are optional).
        Assert.Equal(
            "mutation SystemCommunicationPipelineDeploy($rtId: OctoObjectId!, $input: SystemCommunicationPipelineDeployMethodInput, $idempotencyKey: String) { " +
            "runtime { systemCommunicationPipelines { deploy(rtId: $rtId, input: $input, idempotencyKey: $idempotencyKey) { invocationId } } } }",
            PipelineDeployMethodClient.DeployDocument);
        Assert.Equal("System.Communication/Pipeline.Deploy-1", PipelineDeployMethodClient.DeployMethodId);
        Assert.Equal(["PIPELINE_ADAPTER_NOT_ASSIGNED", "PIPELINE_DEPLOY_REJECTED", "PIPELINE_DEPLOY_FAILED"],
            PipelineDeployMethodClient.DeclaredErrorCodes);
    }

    [Fact]
    public async Task ACallSendsTheTargetTheAdapterAndTheDefinition_AndASuccessCarriesTheInvocationId()
    {
        Answer(errorCode: null);

        var result = await new PipelineDeployMethodClient(_tenant).DeployAsync(PipelineRtId, AdapterRtId, Definition);

        Assert.True(result.IsSuccess);
        Assert.Equal("inv-1", result.InvocationId);
        var request = Assert.Single(_requests);
        Assert.Equal(PipelineDeployMethodClient.DeployDocument, request.Query);
        Assert.Equal(PipelineDeployMethodClient.DeployOperationName, request.OperationName);
        using var variables = JsonDocument.Parse(JsonSerializer.Serialize(request.Variables, request.Variables!.GetType()));
        Assert.Equal(PipelineRtId, variables.RootElement.GetProperty("rtId").GetString());
        var input = variables.RootElement.GetProperty("input");
        Assert.Equal(AdapterRtId, input.GetProperty("adapterRtId").GetString());
        Assert.Equal(Definition, input.GetProperty("pipelineDefinition").GetString());
    }

    [Fact]
    public async Task ADeclaredError_ComesBackAsTheResult()
    {
        Answer("PIPELINE_DEPLOY_FAILED");

        var result = await new PipelineDeployMethodClient(_tenant).DeployAsync(PipelineRtId, AdapterRtId, Definition);

        Assert.False(result.IsSuccess);
        Assert.Equal("PIPELINE_DEPLOY_FAILED", result.Error!.Code);
    }

    [Fact]
    public async Task MethodForbidden_IsThrownWithItsCode()
    {
        Answer("METHOD_FORBIDDEN");

        var e = await Assert.ThrowsAsync<CkMethodCallException>(() =>
            new PipelineDeployMethodClient(_tenant).DeployAsync(PipelineRtId, AdapterRtId, Definition));

        Assert.Equal("METHOD_FORBIDDEN", e.Error.Code);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("https://assets.example.com/", true)]
    public void TheSwitchIsPerAdapter_ExactlyWhenTheAssetRepositoryUriIsSet(string? uri, bool configured)
    {
        var factory = Factory(uri);

        Assert.Equal(configured, factory.IsConfigured);
        if (!configured)
        {
            Assert.Throws<InvalidOperationException>(() => factory.Create("t1", "token"));
        }
    }

    [Fact]
    public void TheFactoryAddressesTheTenantOfTheCallOnTheConfiguredAssetRepository()
    {
        var client = Factory("https://assets.example.com/").Create("deploy-tenant", "token");

        var methodClient = Assert.IsType<PipelineDeployMethodClient>(client);
        var tenantClient = Assert.IsType<TenantClient>(methodClient.Tenant);
        Assert.Equal("https://assets.example.com/", tenantClient.Options.EndpointUri);
        Assert.Equal("deploy-tenant", tenantClient.Options.TenantId);
    }

    [Theory]
    [InlineData(null, PipelineDeployPathStartupLog.RestPathMessage)]
    [InlineData("https://assets.example.com/", PipelineDeployPathStartupLog.MethodPathMessage)]
    public async Task StartupLogsOneInformationLineNamingThePath_NeverTheUri(string? uri, string expected)
    {
        var logger = new CapturingLogger();

        await new PipelineDeployPathStartupLog(Factory(uri), logger).StartAsync(CancellationToken.None);

        var (level, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, level);
        Assert.Equal(expected, message);
        Assert.DoesNotContain("assets.example.com", message);
    }

    // ------------------------------------------------------------------ AB#10404: refused URIs

    [Theory]
    [InlineData("http://leakhost.example.com/")]
    [InlineData("HTTP://asset-repo.octo.svc/")]
    // AB#10420: a bare service name and a short *.svc name over plain http.
    [InlineData("http://asset-repo:8080/")]
    [InlineData("http://leakhost.octo.svc/")]
    [InlineData("https://leakuser:leakpw@assets.example.com/")]
    [InlineData(@"https://assets.example.com\evil/")]
    [InlineData(" https://assets.example.com/ ")]
    public void ARefusedUri_IsNeitherTheMethodPathNorTheRestPath_AndCreateNeverNamesTheValue(string uri)
    {
        var factory = Factory(uri);

        Assert.False(factory.IsConfigured);
        Assert.True(factory.IsRefused);
        Assert.NotNull(factory.RefusalReason);
        var e = Assert.Throws<InvalidOperationException>(() => factory.Create("t1", "token"));
        Assert.Contains("refused (value not shown)", e.Message);
        Assert.DoesNotContain("leak", e.Message);
        Assert.DoesNotContain("assets.example.com", e.Message);
    }

    [Theory]
    [InlineData("http://octo-mesh-asset-rep-services.octo.svc.cluster.local/")]
    [InlineData("http://asset-repo.octo.svc.cluster.local:8080/")]
    [InlineData("https://assets.example.com:8443/base/")]
    public void AClusterInternalOrHttpsUri_IsTheMethodPath(string uri)
    {
        var factory = Factory(uri);

        Assert.True(factory.IsConfigured);
        Assert.False(factory.IsRefused);
        Assert.Null(factory.RefusalReason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnUnsetUri_IsNotRefused(string? uri)
    {
        Assert.False(Factory(uri).IsRefused);
    }

    [Theory]
    [InlineData("http://leakhost.example.com/", "must use https")]
    [InlineData("https://leakuser:leakpw@assets.example.com/", "without user info")]
    public async Task StartupLogsOneErrorLineForARefusedUri_NeverTheValue(string uri, string reasonPart)
    {
        var logger = new CapturingLogger();

        await new PipelineDeployPathStartupLog(Factory(uri), logger).StartAsync(CancellationToken.None);

        var (level, message) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.StartsWith(PipelineDeployPathStartupLog.RefusedPathMessagePrefix, message);
        Assert.Contains(reasonPart, message);
        Assert.DoesNotContain("leak", message);
        Assert.DoesNotContain("assets.example.com", message);
    }

    private static ServiceAccountPipelineDeployMethodFactory Factory(string? uri) =>
        new(Options.Create(new AdapterOptions { AssetRepositoryServicesUri = uri }));

    /// <summary>Answers the client's mutation like the method gateway: an invocation id, or the error of a code.</summary>
    private void Answer(string? errorCode)
    {
        A.CallTo(_tenant).Where(c => c.Method.Name == nameof(ITenantClient.SendMutationAsync))
            .WithNonVoidReturnType()
            .ReturnsLazily(call =>
            {
                _requests.Add((GraphQLRequest)call.Arguments[0]!);
                var responseType = call.Method.ReturnType.GetGenericArguments()[0];
                if (errorCode != null)
                {
                    var error = new QlQueryErrorException("GraphQL error",
                    [
                        new GraphQLError
                        {
                            Message = $"The CK method call failed: {errorCode}",
                            Extensions = new Map
                            {
                                ["code"] = errorCode,
                                ["parameters"] = new Dictionary<string, object?>
                                    { ["methodId"] = PipelineDeployMethodClient.DeployMethodId }
                            }
                        }
                    ]);
                    var fromException = typeof(Task).GetMethods()
                        .Single(m => m.Name == nameof(Task.FromException) && m.IsGenericMethod)
                        .MakeGenericMethod(responseType);
                    return fromException.Invoke(null, [error])!;
                }

                var response = Activator.CreateInstance(responseType, true)!;
                responseType.GetProperty("InvocationId")!.SetValue(response, "inv-1");
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(responseType)
                    .Invoke(null, [response])!;
            });
    }

    private sealed class CapturingLogger : ILogger<PipelineDeployPathStartupLog>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
