using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     <c>LlmQuery@1</c> with <c>keySource: Central</c> runs on the central Meshmakers key through the AI service's
///     LLM gateway.
///     <para>
///         Invariant: the run's only credential is the pipeline service account's gateway token, sent as bearer to
///         <c>{Adapter:LlmGatewayUrl}/llm/anthropic/v1/messages</c> and nowhere else; no tenant key is read for sending,
///         the Configured path is never taken, and neither the token nor a key reaches an error, a log line or the
///         data. <c>keySource: Configured</c> (the default) never asks for a gateway token.
///     </para>
///     <para>
///         Abuse cases, one test each: an AiConfiguration with an apiKey, with a baseUrl, with a sealed
///         providerEndpoint; a provider other than Anthropic; a missing or malformed gateway URL; no gateway token; a
///         tenant key in the configuration hand-over of another node (never on the wire); a gateway that echoes the
///         token it got (masked in log, error and data).
///     </para>
///     The node runs with a real node context, so the secret registry and the redaction are the pipeline's own; the
///     gateway and the MCP server are scripted, no paid call is made.
/// </summary>
public class LlmQueryNodeCentralKeyTests
{
    private const string AiConfigName = "ai";
    private const string GatewayUrl = "https://ai.example.test";
    private const string GatewayMessages = GatewayUrl + "/llm/anthropic/v1/messages";
    private const string GatewayToken = "test-token-gateway-eyJhbGciOiJub25lIn0.central";
    private const string TenantKey = "test-key-tenant-sk-0123456789abcdef";
    private const string SealedKey = "test-key-sealed-sk-fedcba9876543210";

    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();
    private readonly Wire _wire = new();
    private string? _aiConfiguration;
    private string? _token = GatewayToken;
    private string? _gatewayUrl = GatewayUrl;

    public LlmQueryNodeCentralKeyTests()
    {
        var configuration = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => configuration.IsDefined(AiConfigName)).ReturnsLazily(() => _aiConfiguration != null);
        A.CallTo(() => configuration.GetRawJson(AiConfigName)).ReturnsLazily(() => _aiConfiguration!);
        A.CallTo(() => _etlContext.TenantId).Returns("testTenant");
        A.CallTo(() => _etlContext.VerifiedPrincipal).Returns(null);
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(configuration);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).ReturnsLazily(() => ValueTask.FromResult<string?>(_token));
    }

    /// <summary>Every request with where it went and which credentials it carried.</summary>
    private sealed class Wire : HttpMessageHandler
    {
        public List<(string Url, string? Authorization, bool HasApiKey, string Body)> Requests { get; } = [];

        /// <summary>The answer; the default is a plain text answer.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage>? Answer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Headers.Contains("x-api-key"), body));
            return Answer?.Invoke(request) ?? Json(HttpStatusCode.OK,
                """{"stop_reason":"end_turn","content":[{"type":"text","text":"the answer"}],"usage":{"input_tokens":10,"output_tokens":2}}""");
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private (LlmQueryNode Node, DataContextImpl DataContext, INodeContext NodeContext, NodeDelegate Next) Prepare(
        LlmQueryNodeConfiguration config)
    {
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_wire, false));

        var dataContext = new DataContextImpl(JsonDocument.Parse("""{"text":"some content"}"""));
        var nodeContext = NodeContext.CreateRootNodeContext(new ServiceCollection().BuildServiceProvider(),
                _logger, dataContext)
            .RegisterChildNode("LlmQueryNode", 0, config, dataContext);
        var next = A.Fake<NodeDelegate>();
        var options = Microsoft.Extensions.Options.Options.Create(
            new MeshAdapterConfiguration { LlmGatewayUrl = _gatewayUrl });

        return (new LlmQueryNode(next, _etlContext, factory, A.Fake<IServiceAccountTokenService>(), options),
            dataContext, nodeContext, next);
    }

    private static LlmQueryNodeConfiguration Central(bool continueOnError = false) => new()
    {
        KeySource = LlmKeySource.Central,
        ApiKeyConfigurationName = AiConfigName,
        Model = "claude-node-model",
        Question = "What is it about?",
        Path = "$.text",
        TargetPath = "$.out",
        ResponseFormat = "text",
        ContinueOnError = continueOnError
    };

    private string EverythingLogged()
    {
        var text = new StringBuilder();
        foreach (var argument in Fake.GetCalls(_logger).SelectMany(call => call.Arguments))
        {
            if (argument is object[] values)
            {
                foreach (var value in values)
                {
                    text.AppendLine(value?.ToString());
                }
            }
            else
            {
                text.AppendLine(argument?.ToString());
            }
        }

        return text.ToString();
    }

    private async Task<string> AssertRefusedBeforeAnyRequest(LlmQueryNodeConfiguration config)
    {
        var (node, dataContext, nodeContext, next) = Prepare(config);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            node.ProcessObjectAsync(dataContext, nodeContext));

        Assert.Empty(_wire.Requests);
        A.CallTo(() => next.Invoke(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
        Assert.DoesNotContain(TenantKey, ex.Message);
        Assert.DoesNotContain(SealedKey, ex.Message);
        Assert.DoesNotContain(TenantKey, EverythingLogged());
        Assert.DoesNotContain(SealedKey, EverythingLogged());
        return ex.Message;
    }

    // ---- Abuse cases: configurations that would put a tenant key or endpoint on the central path ----

    [Fact]
    public async Task Central_WithAnApiKeyInTheAiConfiguration_IsRefusedBeforeAnyRequest_NamingTheAttributeOnly()
    {
        _aiConfiguration = new JsonObject { ["apiKey"] = TenantKey, ["aiModel"] = "claude-test" }.ToJsonString();

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("keySource Central", message);
        Assert.Contains("it sets apiKey", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Central_WithABaseUrlInTheAiConfiguration_IsRefusedBeforeAnyRequest()
    {
        _aiConfiguration = new JsonObject
        {
            ["baseUrl"] = "https://my-resource.services.ai.azure.com/anthropic", ["aiModel"] = "claude-test"
        }.ToJsonString();

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("it sets baseUrl", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Central_WithASealedProviderEndpoint_IsRefusedBeforeAnyRequest_WithoutItsKey()
    {
        _aiConfiguration = new JsonObject
        {
            ["providerEndpoint"] = new JsonObject
            {
                ["baseUrl"] = "https://my-resource.services.ai.azure.com/anthropic", ["apiKey"] = SealedKey
            }.ToJsonString(),
            ["apiKey"] = TenantKey
        }.ToJsonString();

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("it sets apiKey, providerEndpoint", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Central_WithAWhitespaceOnlyProviderEndpoint_IsRefusedBeforeAnyRequest()
    {
        // The endpoint's own reader treats whitespace as a set but malformed endpoint, so Central refuses it too.
        _aiConfiguration = new JsonObject { ["providerEndpoint"] = "   ", ["aiModel"] = "claude-test" }.ToJsonString();

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("it sets providerEndpoint", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Central_WithAProviderOtherThanAnthropic_IsRefusedBeforeAnyRequest()
    {
        var message = await AssertRefusedBeforeAnyRequest(Central() with { Provider = LlmProvider.OpenAiCompatible });

        Assert.Contains("works only with provider Anthropic, not OpenAiCompatible", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    [InlineData("ftp://ai.example.test")]
    [InlineData("https://user:pw@ai.example.test")]
    [InlineData("https://ai.example.test?key=1")]
    public async Task Central_WithoutAValidGatewayUrl_IsRefusedBeforeAnyRequest_AndAcquiresNoToken(string? gatewayUrl)
    {
        _gatewayUrl = gatewayUrl;

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("'Adapter:LlmGatewayUrl'", message);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Central_WithoutAGatewayToken_IsRefusedBeforeAnyRequest_AndNeverFallsBackToAKey(string? token)
    {
        _token = token;
        _aiConfiguration = new JsonObject { ["aiModel"] = "claude-test" }.ToJsonString();

        var message = await AssertRefusedBeforeAnyRequest(Central());

        Assert.Contains("scope ai.llm.invoke", message);
    }

    [Fact]
    public async Task Central_ATenantKeyOfAnotherNode_NeverReachesTheWire_OnlyTheGatewayTokenGoesToTheGateway()
    {
        // Another node's AiConfiguration in the same hand-over holds the tenant key.
        var configuration = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => configuration.IsDefined(A<string>._)).Returns(true);
        A.CallTo(() => configuration.GetRawJson("other")).Returns(
            new JsonObject { ["apiKey"] = TenantKey }.ToJsonString());
        A.CallTo(() => configuration.GetRawJson(AiConfigName)).Returns(
            new JsonObject { ["aiModel"] = "claude-test" }.ToJsonString());
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(configuration);
        var (node, dataContext, nodeContext, _) = Prepare(Central());

        await node.ProcessObjectAsync(dataContext, nodeContext);

        var request = Assert.Single(_wire.Requests);
        Assert.Equal(GatewayMessages, request.Url);
        Assert.Equal("Bearer " + GatewayToken, request.Authorization);
        Assert.False(request.HasApiKey);
        Assert.DoesNotContain(TenantKey, request.Body);
        Assert.Equal("the answer", dataContext.Get<string>("$.out"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Central_AGatewayEchoingTheToken_IsMaskedInTheLogTheErrorAndTheData(bool continueOnError)
    {
        _aiConfiguration = new JsonObject { ["aiModel"] = "claude-test" }.ToJsonString();
        _wire.Answer = request => Json(HttpStatusCode.Forbidden,
            $$$"""{"type":"error","error":{"type":"permission_error","message":"rejected '{{{request.Headers.Authorization}}}'"},"code":"AiKeySourceNotCentral"}""");
        var (node, dataContext, nodeContext, _) = Prepare(Central(continueOnError));

        var recorded = string.Empty;
        try
        {
            await node.ProcessObjectAsync(dataContext, nodeContext);
            Assert.True(continueOnError);
        }
        catch (Exception thrown) when (!continueOnError)
        {
            recorded = nodeContext.SecretRegistry!.RedactException(thrown).ToString();
        }

        // The gateway must have received the token, or its echo would prove nothing.
        Assert.Equal("Bearer " + GatewayToken, Assert.Single(_wire.Requests).Authorization);
        var logged = EverythingLogged();
        Assert.Contains("AiKeySourceNotCentral", logged + recorded);
        Assert.Contains(PipelineSecretRegistry.Mask, logged + recorded);
        Assert.DoesNotContain(GatewayToken, logged);
        Assert.DoesNotContain(GatewayToken, recorded);
        Assert.DoesNotContain(GatewayToken, dataContext.Get<JsonNode>("$")!.ToJsonString());
    }

    // ---- continueOnError, model resolution, refusals, the default ----

    [Fact]
    public async Task Central_AConfigurationError_WithContinueOnError_IsLogged_AndTheDataIsPassedOn()
    {
        _aiConfiguration = new JsonObject { ["apiKey"] = TenantKey }.ToJsonString();
        var (node, dataContext, nodeContext, next) = Prepare(Central(continueOnError: true));

        await node.ProcessObjectAsync(dataContext, nodeContext);

        Assert.Empty(_wire.Requests);
        A.CallTo(() => next.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        var logged = EverythingLogged();
        Assert.Contains("it sets apiKey", logged);
        Assert.DoesNotContain(TenantKey, logged);
        Assert.Null(dataContext.Get<JsonNode>("$.out"));
    }

    [Fact]
    public async Task Central_WithoutANodeModel_TheAiConfigurationSuppliesModelMaxTokensAndTemperature()
    {
        _aiConfiguration = new JsonObject
        {
            ["aiModel"] = "claude-config-model", ["maxTokens"] = 1234, ["temperature"] = 0.5
        }.ToJsonString();
        var (node, dataContext, nodeContext, _) = Prepare(Central() with { Model = null });

        await node.ProcessObjectAsync(dataContext, nodeContext);

        var body = JsonNode.Parse(Assert.Single(_wire.Requests).Body)!;
        Assert.Equal("claude-config-model", body["model"]!.GetValue<string>());
        Assert.Equal(1234, body["max_tokens"]!.GetValue<int>());
        Assert.Equal(0.5, body["temperature"]!.GetValue<double>());
    }

    [Fact]
    public async Task Central_TheNodesModel_WinsOverTheAiConfigurationsAiModel_AndTheRunLogsItsSource()
    {
        _aiConfiguration = new JsonObject { ["aiModel"] = "claude-config-model", ["maxTokens"] = 1234 }.ToJsonString();
        var (node, dataContext, nodeContext, _) = Prepare(Central());

        await node.ProcessObjectAsync(dataContext, nodeContext);

        var body = JsonNode.Parse(Assert.Single(_wire.Requests).Body)!;
        Assert.Equal("claude-node-model", body["model"]!.GetValue<string>());
        Assert.Equal(1234, body["max_tokens"]!.GetValue<int>());
        Assert.Contains("Using AI model 'claude-node-model' from the node", EverythingLogged());
    }

    [Fact]
    public async Task Central_WithoutAnAiConfiguration_TheNodesModelAndMaxTokensAreUsed()
    {
        var (node, dataContext, nodeContext, _) =
            Prepare(Central() with { ApiKeyConfigurationName = null, MaxTokens = 321 });

        await node.ProcessObjectAsync(dataContext, nodeContext);

        var body = JsonNode.Parse(Assert.Single(_wire.Requests).Body)!;
        Assert.Equal("claude-node-model", body["model"]!.GetValue<string>());
        Assert.Equal(321, body["max_tokens"]!.GetValue<int>());
        Assert.Null(body["temperature"]);
    }

    [Fact]
    public async Task Central_WithoutAnyModel_FailsBeforeAnyRequest()
    {
        var (node, dataContext, nodeContext, _) = Prepare(Central() with { ApiKeyConfigurationName = null, Model = null });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => node.ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("AI model is required. Set 'model' on the node, a model on the AiPromptTemplate or 'aiModel'",
            ex.ToString());
        Assert.Empty(_wire.Requests);
    }

    [Fact]
    public async Task Central_TheSpendCapRefusal_FailsTheNodeWithTheGatewaysCode_AfterOneCall()
    {
        _wire.Answer = _ => Json(HttpStatusCode.TooManyRequests,
            """{"type":"error","error":{"type":"octo_spend_cap_reached","message":"cap reached"},"code":"AiSpendCapReached","details":{"capEur":0.01,"spentEur":0.0123,"resetsAt":"2027-01-01T00:00:00Z"}}""");
        var (node, dataContext, nodeContext, _) = Prepare(Central());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => node.ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("AiSpendCapReached", ex.ToString());
        Assert.Contains("Monthly LLM cap of EUR 0.01 reached", ex.ToString());
        Assert.Single(_wire.Requests);
    }

    [Fact]
    public async Task Configured_IsTheDefault_AndNeverAsksForAGatewayToken()
    {
        _aiConfiguration = new JsonObject { ["apiKey"] = TenantKey, ["aiModel"] = "claude-test" }.ToJsonString();
        var config = Central() with { KeySource = LlmKeySource.Configured };
        var (node, dataContext, nodeContext, _) = Prepare(config);

        await node.ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(LlmKeySource.Configured, new LlmQueryNodeConfiguration().KeySource);
        var request = Assert.Single(_wire.Requests);
        Assert.StartsWith("https://api.anthropic.com/", request.Url);
        Assert.True(request.HasApiKey);
        A.CallTo(() => _etlContext.GetLlmGatewayTokenAsync()).MustNotHaveHappened();
    }

    // ---- The same pipeline on the central key: LlmQuery@1 sends what AnthropicAiQuery@1 sends ----

    private static IReadOnlyList<string> GatewayRequests(AnthropicAiQueryGoldenScenario scenario) =>
        Regex.Split(scenario.Transcript, "(?==== request )")
            .Where(r => r.Contains(" " + AnthropicAiQueryGoldenScenario.GatewayBaseUrl + "/", StringComparison.Ordinal))
            .ToList();

    /// <summary>
    ///     Runs one pipeline shape on the central key through <c>AnthropicAiQuery@1</c> and through
    ///     <c>LlmQuery@1</c> and compares what reached the gateway and what the run left in the data.
    /// </summary>
    private static async Task<AnthropicAiQueryGoldenScenario> AssertSameAsAnthropicAiQueryOnTheCentralKey(
        Func<(AnthropicAiQueryGoldenScenario Scenario, AnthropicAiQueryNodeConfiguration Config)> shape)
    {
        var (before, beforeConfig) = shape();
        before.UseCentralKeyAiConfiguration();
        await before.RunCentralAsync(beforeConfig);

        var (after, afterConfig) = shape();
        after.UseCentralKeyAiConfiguration();
        await after.RunLlmQueryCentralAsync(afterConfig);

        Assert.NotEmpty(after.ProviderBodies);
        Assert.Equal(before.ProviderBodies, after.ProviderBodies);
        Assert.Equal(before.FinalData, after.FinalData);
        var requests = GatewayRequests(after);
        Assert.Equal(after.ProviderBodies.Count, requests.Count);
        Assert.All(requests, r =>
        {
            Assert.Contains($"POST {AnthropicAiQueryGoldenScenario.GatewayBaseUrl}/llm/anthropic/v1/messages ===", r);
            Assert.Contains("authorization: Bearer <the gateway token of the pipeline service account>", r);
            Assert.DoesNotContain("x-api-key", r, StringComparison.OrdinalIgnoreCase);
        });
        Assert.DoesNotContain("api.anthropic.com", after.Transcript);
        Assert.DoesNotContain("<the api key of the AiConfiguration>", after.Transcript);
        Assert.DoesNotContain("<AN UNEXPECTED CREDENTIAL>", after.Transcript);
        return after;
    }

    [Fact]
    public async Task Central_DocumentAnalysis_SendsWhatAnthropicAiQuerySends()
    {
        await AssertSameAsAnthropicAiQueryOnTheCentralKey(AnthropicAiQueryGoldenScenario.DocumentAnalysis);
    }

    [Fact]
    public async Task Central_KnowledgeGeneration_PromptTemplateSchemaAndRepairCall_SendWhatAnthropicAiQuerySends()
    {
        var after = await AssertSameAsAnthropicAiQueryOnTheCentralKey(
            AnthropicAiQueryGoldenScenario.KnowledgeGeneration);

        Assert.Equal(2, after.ProviderBodies.Count); // the answer and the repair call
    }

    [Fact]
    public async Task Central_ChatWithMcpTools_ToolRoundsGoToTheGateway_AndMcpGetsTheDelegatedToken()
    {
        var after = await AssertSameAsAnthropicAiQueryOnTheCentralKey(
            AnthropicAiQueryGoldenScenario.ChatWithMcpTools);

        Assert.Equal(2, after.ProviderBodies.Count); // the tool_use round and the final answer
        AssertEveryMcpRequestCarriesTheDelegatedToken(after);
    }

    [Fact]
    public async Task Central_ToolLoopOutlastingTheToken_SendsTheRenewedTokenOnTheNextModelCall()
    {
        var (scenario, config) = AnthropicAiQueryGoldenScenario.ChatWithMcpTools();
        scenario.UseCentralKeyAiConfiguration();

        // The check before the run and the first model call get the first token; it has expired by the second call.
        await scenario.RunLlmQueryCentralAsync(config, AnthropicAiQueryGoldenScenario.GatewayToken,
            AnthropicAiQueryGoldenScenario.GatewayToken, AnthropicAiQueryGoldenScenario.RenewedGatewayToken);

        var requests = GatewayRequests(scenario);
        Assert.Equal(2, requests.Count);
        Assert.Contains("authorization: Bearer <the gateway token of the pipeline service account>", requests[0]);
        Assert.Contains("authorization: Bearer <the renewed gateway token of the pipeline service account>",
            requests[1]);
        Assert.DoesNotContain("<AN UNEXPECTED CREDENTIAL>", scenario.Transcript);
        AssertEveryMcpRequestCarriesTheDelegatedToken(scenario);
    }

    private static void AssertEveryMcpRequestCarriesTheDelegatedToken(AnthropicAiQueryGoldenScenario scenario)
    {
        var mcpRequests = Regex.Split(scenario.Transcript, "(?==== request )")
            .Where(r => r.StartsWith("=== request ", StringComparison.Ordinal) &&
                        !r.Contains(" " + AnthropicAiQueryGoldenScenario.GatewayBaseUrl + "/", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(mcpRequests);
        Assert.All(mcpRequests, r =>
        {
            Assert.Contains("https://mcp.example.test", r.Split('\n')[0]);
            Assert.Contains("authorization: Bearer <the delegated token of the caller>", r);
        });
    }

    [Fact]
    public async Task Central_Attachments_AreSentAsOnTheConfiguredPath()
    {
        var jpeg = Convert.ToBase64String(TestImages.Jpeg(32, 24));
        var after = await AssertSameAsAnthropicAiQueryOnTheCentralKey(() =>
        {
            var scenario = new AnthropicAiQueryGoldenScenario(new JsonObject
            {
                ["ocr"] = new JsonObject { ["text"] = "UNREADABLE" },
                ["upload"] = new JsonObject { ["photo"] = jpeg }
            }.ToJsonString());
            scenario.Configuration[AnthropicAiQueryGoldenScenario.AiConfigName] =
                ("""{"apiKey":"test-key-golden-0001","aiModel":"claude-sonnet-4-6"}""", null);
            scenario.AnthropicAnswers.Enqueue(AnthropicAiQueryGoldenScenario.AnthropicText("""{"total":"12.40"}""",
                900, 20));
            return (scenario, new AnthropicAiQueryNodeConfiguration
            {
                ApiKeyConfigurationName = AnthropicAiQueryGoldenScenario.AiConfigName,
                Question = "Read the receipt total.",
                Path = "$.ocr.text",
                AttachmentPaths = ["$.upload.photo"],
                ResponseFormat = "json",
                TargetPath = "$.ai"
            });
        });

        var content = JsonNode.Parse(Assert.Single(after.ProviderBodies))!["messages"]!.AsArray().Last()!["content"]!;
        Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
        Assert.Equal(jpeg, content[0]!["source"]!["data"]!.GetValue<string>());
    }
}
