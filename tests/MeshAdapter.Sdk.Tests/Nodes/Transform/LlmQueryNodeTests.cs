using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     <c>LlmQuery@1</c> as a whole node with a real node context: what it hands the engine, where its
///     requests go (public API or the configured base URL) and how it treats the temperature. The engine's
///     own rules are pinned by <see cref="LlmQueryEngineTests" />, the wire by the golden requests.
/// </summary>
public class LlmQueryNodeTests
{
    private const string AiConfigName = "ai";
    private const string ApiKey = "test-key-llmquery-0001";

    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly IGlobalConfiguration _configuration = A.Fake<IGlobalConfiguration>();
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();
    private readonly ProviderWire _wire = new();
    private string _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test"}""";

    public LlmQueryNodeTests()
    {
        A.CallTo(() => _etlContext.TenantId).Returns("testTenant");
        A.CallTo(() => _etlContext.TenantRepository).Returns(A.Fake<ITenantRepository>());
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(_configuration);
        A.CallTo(() => _configuration.IsDefined(AiConfigName)).Returns(true);
        A.CallTo(() => _configuration.GetRawJson(AiConfigName)).ReturnsLazily(() => _aiConfiguration);
    }

    private static LlmQueryNodeConfiguration Config() => new()
    {
        ApiKeyConfigurationName = AiConfigName,
        Question = "What is it about?",
        Path = "$.text",
        TargetPath = "$.out",
        ResponseFormat = "text"
    };

    private async Task<JsonNode> RunAsync(LlmQueryNodeConfiguration config)
    {
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_wire, false));

        using var document = JsonDocument.Parse("""{"text":"some content"}""");
        using var dataContext = new DataContextImpl(document.RootElement);
        var nodeContext = NodeContext.CreateRootNodeContext(new ServiceCollection().BuildServiceProvider(),
                _logger, dataContext)
            .RegisterChildNode("LlmQueryNode", 0, config, dataContext);

        var node = new LlmQueryNode(A.Fake<NodeDelegate>(), _etlContext, factory,
            A.Fake<IServiceAccountTokenService>());
        await node.ProcessObjectAsync(dataContext, nodeContext);
        return dataContext.Get<JsonNode>("$")!;
    }

    private IEnumerable<string> Warnings() =>
        Fake.GetCalls(_logger)
            .Where(c => c.Method.Name.Contains("Warn", StringComparison.Ordinal))
            .SelectMany(c => c.Arguments.OfType<string>());

    [Fact]
    public void ToOptions_MapsTheConfiguration_WithoutAnInlineKey()
    {
        var config = Config() with
        {
            Identity = NodeExecutionIdentity.Caller,
            McpServiceAccountConfigName = "sa",
            McpServerUrl = "https://mcp.example.test",
            McpToolNames = ["query_entities"],
            MaxToolResultChars = 1234,
            Temperature = 0.2,
            PromptTemplateName = "tpl",
            UsageOutputPath = "$.usage",
            CacheSource = true
        };

        var options = LlmQueryNode.ToOptions(config);

        Assert.Equal("LlmQuery@1", options.NodeDisplayName);
        Assert.Equal("OctoMesh-LlmQueryNode", options.McpClientName);
        Assert.Equal(LlmQueryNodeConfiguration.DefaultSystemPrompt, options.DefaultSystemPrompt);
        Assert.Null(options.ApiKey);
        Assert.Equal(AiConfigName, options.ApiKeyConfigurationName);
        Assert.True(options.DelegatesToCaller);
        Assert.True(options.McpDelegateToCaller);
        Assert.Equal(1234, options.MaxToolResultChars);
        Assert.Equal(0.2, options.Temperature);
        Assert.Equal(4096, options.MaxTokens);
        Assert.Equal(10, options.MaxToolRounds);
        Assert.Equal("tpl", options.PromptTemplateName);
        Assert.Equal("$.usage", options.UsageOutputPath);
        Assert.True(options.CacheSource);
        Assert.Equal("$.text", options.Path);
        Assert.Equal("$.out", options.TargetPath);

        Assert.False(options.HasInlineApiKeyOption);
        Assert.True(options.TemperatureIsOptional);
        Assert.False(LlmQueryNode.ToOptions(Config()).DelegatesToCaller);
        Assert.Null(LlmQueryNode.ToOptions(Config()).Temperature);
        Assert.Equal(2.0, options.MaxTemperature);
        Assert.Equal("Anthropic", options.ProviderName);
    }

    [Theory]
    [InlineData("0.0", 0.0)]
    [InlineData("1.0", 1.0)]
    [InlineData("1.5", 1.5)] // OpenAI-compatible range; Anthropic refuses it itself
    [InlineData("2.0", 2.0)]
    public void TheAiConfigurationTemperature_UpToTwo_IsTaken(string temperature, double expected)
    {
        _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test","temperature":{{temperature}}}""";

        var resolved = LlmQueryEngine.ResolveTemperature(LlmQueryNode.ToOptions(Config()), _etlContext,
            A.Fake<INodeContext>());

        Assert.Equal(expected, resolved);
    }

    [Theory]
    [InlineData("-0.1")]
    [InlineData("2.5")]
    public void AnAiConfigurationTemperatureOutsideZeroToTwo_FallsBackToTheNode(string temperature)
    {
        _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test","temperature":{{temperature}}}""";
        var config = Config();
        config.Temperature = 0.4;

        var resolved = LlmQueryEngine.ResolveTemperature(LlmQueryNode.ToOptions(config), _etlContext,
            A.Fake<INodeContext>());

        Assert.Equal(0.4, resolved);
    }

    private const string SealedKey = "test-key-sealed-0002";
    private const string FoundryUrl = "https://my-resource.services.ai.azure.com/anthropic";

    /// <summary>The AiConfiguration with the configuration key and a sealed endpoint holding the given text.</summary>
    private static string WithProviderEndpoint(JsonNode? providerEndpoint) =>
        new JsonObject
        {
            ["apiKey"] = ApiKey,
            ["aiModel"] = "claude-test",
            ["providerEndpoint"] = providerEndpoint
        }.ToJsonString();

    private static string Sealed(string baseUrl, string? apiKey) =>
        apiKey == null
            ? new JsonObject { ["baseUrl"] = baseUrl }.ToJsonString()
            : new JsonObject { ["baseUrl"] = baseUrl, ["apiKey"] = apiKey }.ToJsonString();

    private string EverythingLogged() =>
        string.Join("\n", Fake.GetCalls(_logger).SelectMany(c => c.Arguments)
            .SelectMany(a => a is object?[] values ? values : new[] { a }).Select(a => a?.ToString()));

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "")]
    public async Task WithoutAProviderEndpoint_TheConfigurationKeyGoesToThePublicApi(bool present, string? value)
    {
        if (present)
        {
            _aiConfiguration = WithProviderEndpoint(value == null ? null : JsonValue.Create(value));
        }

        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        var data = await RunAsync(Config());

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        var request = Assert.Single(_wire.Requests);
        Assert.Equal("POST https://api.anthropic.com/v1/messages", request.Line);
        Assert.Equal(ApiKey, request.ApiKey);
    }

    [Theory]
    [InlineData(FoundryUrl)]
    [InlineData(FoundryUrl + "/")]
    public async Task ASealedEndpointWithAKey_GetsOnePostWithItsOwnKey_AndNeverTheConfigurationKey(string baseUrl)
    {
        _aiConfiguration = WithProviderEndpoint(Sealed(baseUrl, SealedKey));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        var data = await RunAsync(Config());

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {FoundryUrl}/v1/messages", request.Line);
        Assert.Equal(SealedKey, request.ApiKey);
        Assert.DoesNotContain(_wire.Requests, r => r.ApiKey == ApiKey);
        // The endpoint is logged, its key is not.
        var logged = EverythingLogged();
        Assert.Contains($"Provider endpoint {FoundryUrl} from the providerEndpoint of AiConfiguration '{AiConfigName}'",
            logged, StringComparison.Ordinal);
        Assert.DoesNotContain(SealedKey, logged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AKeylessSealedEndpoint_GetsNoKeyHeader_AndTheConfigurationKeyIsIgnored(string? sealedKey)
    {
        _aiConfiguration = WithProviderEndpoint(Sealed("http://localhost:11434", sealedKey));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        var data = await RunAsync(Config());

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        var request = Assert.Single(_wire.Requests);
        Assert.Equal("POST http://localhost:11434/v1/messages", request.Line);
        Assert.Null(request.ApiKey);
        Assert.Contains("(no key)", EverythingLogged(), StringComparison.Ordinal);
    }

    public static TheoryData<string, string> MalformedEndpoints => new()
    {
        // not JSON
        { "{\"baseUrl\": test-key-sealed-0002", "not valid JSON (line" },
        // another JSON shape
        { "[\"" + FoundryUrl + "\"]", "not a JSON object" },
        { "\"" + FoundryUrl + "\"", "not a JSON object" },
        // missing or wrong members
        { "{\"apiKey\":\"test-key-sealed-0002\"}", "'baseUrl' is missing or empty" },
        { "{\"baseUrl\":\"\",\"apiKey\":\"test-key-sealed-0002\"}", "'baseUrl' is missing or empty" },
        { "{\"baseUrl\":42,\"apiKey\":\"test-key-sealed-0002\"}", "'baseUrl' is not a JSON text" },
        { "{\"baseUrl\":\"" + FoundryUrl + "\",\"apiKey\":7}", "'apiKey' is not a JSON text" },
        { "{\"baseUrl\":\"" + FoundryUrl + "\",\"apiKey\":null}", "'apiKey' is not a JSON text" },
        { "{\"baseUrl\":\"" + FoundryUrl + "\",\"apiKey\":\"test-key-sealed-0002\",\"token\":\"x\"}", "a member other than" },
        { "{\"baseUrl\":\"" + FoundryUrl + "\",\"baseUrl\":\"https://evil.example\",\"apiKey\":\"test-key-sealed-0002\"}", "given twice" },
        // the base URL rule
        { "{\"baseUrl\":\"http://llm.example.test\",\"apiKey\":\"test-key-sealed-0002\"}", "without TLS" },
        { "{\"baseUrl\":\"https://llm.example.test/v1?key=test-key-sealed-0002\",\"apiKey\":\"test-key-sealed-0002\"}", "query" },
        // the key pasted into the wrong field: it is not registered as a secret, so it must not be quoted
        { "{\"baseUrl\":\"test-key-sealed-0002\",\"apiKey\":\"" + FoundryUrl + "\"}", "not an absolute URL" },
        { "{\"baseUrl\":\"test-key-sealed-0002\"}", "not an absolute URL" },
        // white space is set, not unset
        { "   ", "not valid JSON" }
    };

    [Theory]
    [MemberData(nameof(MalformedEndpoints))]
    public async Task AMalformedSealedEndpoint_FailsTheNode_WithoutARequest_AndWithoutAPartOfTheValue(string value,
        string reason)
    {
        _aiConfiguration = WithProviderEndpoint(value);

        // continueOnError does not turn a broken endpoint into a skipped query.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config() with { ContinueOnError = true }));

        Assert.Empty(_wire.Requests);
        Assert.Contains($"providerEndpoint of AiConfiguration '{AiConfigName}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(SealedKey, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SealedKey, EverythingLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProviderEndpointThatIsNoText_FailsTheNode_InsteadOfFallingBackToThePublicApi()
    {
        _aiConfiguration = WithProviderEndpoint(new JsonObject { ["baseUrl"] = FoundryUrl, ["apiKey"] = SealedKey });

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config()));

        Assert.Empty(_wire.Requests);
    }

    [Fact]
    public async Task WithoutAKey_TheErrorPointsToTheAiConfiguration_NotToAnOptionTheNodeDoesNotHave()
    {
        _aiConfiguration = """{"aiModel":"claude-test"}""";

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config()));

        Assert.Empty(_wire.Requests);
        Assert.Contains("'apiKey' or a 'providerEndpoint'", ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("'apiKey' on the node", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutATemperatureAnywhere_TheBodyCarriesNone()
    {
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        await RunAsync(Config());

        Assert.False(JsonNode.Parse(Assert.Single(_wire.Requests).Body)!.AsObject().ContainsKey("temperature"));
    }

    [Fact]
    public async Task TheTemperatureOfTheAiConfiguration_IsSent()
    {
        _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test","temperature":0.3}""";
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        await RunAsync(Config());

        Assert.Equal(0.3, JsonNode.Parse(Assert.Single(_wire.Requests).Body)!["temperature"]!.GetValue<double>());
    }

    [Fact]
    public async Task ARefusedTemperature_IsAskedOnceMoreWithoutIt_WithOneWarning_AndTheAnswerIsWritten()
    {
        _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test","temperature":0.3}""";
        _wire.Answers.Enqueue((HttpStatusCode.BadRequest,
            """{"type":"error","error":{"type":"invalid_request_error","message":"`temperature` is deprecated for this model."}}"""));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        var data = await RunAsync(Config());

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        Assert.Equal(2, _wire.Requests.Count);
        var first = JsonNode.Parse(_wire.Requests[0].Body)!.AsObject();
        var second = JsonNode.Parse(_wire.Requests[1].Body)!.AsObject();
        Assert.True(first.ContainsKey("temperature"));
        Assert.False(second.ContainsKey("temperature"));
        first.Remove("temperature");
        Assert.Equal(first.ToJsonString(), second.ToJsonString());
        Assert.Single(Warnings(), w => w.Contains("refused the temperature; LlmQuery@1", StringComparison.Ordinal) &&
            w.Contains("Remove the temperature from the node", StringComparison.Ordinal) &&
            w.EndsWith("Provider answer: invalid_request_error: `temperature` is deprecated for this model.",
                StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiCompatibleWithoutAProviderEndpoint_FailsBeforeAnyRequest_WhateverContinueOnErrorSays(
        bool continueOnError)
    {
        // The AiConfiguration has an apiKey: it must not go to an endpoint nobody configured.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config() with
        {
            Provider = LlmProvider.OpenAiCompatible,
            ContinueOnError = continueOnError
        }));

        Assert.Empty(_wire.Requests);
        Assert.Contains("LlmQuery@1 with provider OpenAiCompatible needs an endpoint: set the Endpoint URL (baseUrl) " +
            $"of AiConfiguration '{AiConfigName}'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("No request was sent.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, ex.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://my-resource.openai.azure.com/openai/v1/")]
    public async Task OpenAiCompatibleWithASealedEndpoint_PostsToChatCompletions_WithItsOwnKeyAsBearer(string baseUrl)
    {
        _aiConfiguration = WithProviderEndpoint(Sealed(baseUrl, SealedKey));
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("the answer"));

        var data = await RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible });

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {baseUrl.TrimEnd('/')}/chat/completions", request.Line);
        Assert.Equal($"Bearer {SealedKey}", Assert.Single(_wire.Authorizations));
        Assert.Null(request.ApiKey);
        Assert.DoesNotContain(ApiKey, request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(SealedKey, EverythingLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAiCompatibleWithAKeylessSealedEndpoint_SendsNoAuthorization()
    {
        _aiConfiguration = WithProviderEndpoint(Sealed("http://127.0.0.1:11434/v1", null));
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("the answer"));

        var data = await RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible });

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        Assert.Equal("POST http://127.0.0.1:11434/v1/chat/completions", Assert.Single(_wire.Requests).Line);
        Assert.Null(Assert.Single(_wire.Authorizations));
    }

    [Fact]
    public async Task OpenAiCompatible_ARefusedTemperature_IsAskedOnceMoreWithoutIt_AndOnlyTheAnsweredCallCounts()
    {
        _aiConfiguration = new JsonObject
        {
            ["aiModel"] = "gpt-test",
            ["temperature"] = 0.3,
            ["providerEndpoint"] = Sealed("https://api.openai.com/v1", SealedKey)
        }.ToJsonString();
        _wire.Answers.Enqueue((HttpStatusCode.BadRequest,
            """{"error":{"message":"Unsupported value: 'temperature' does not support 0.3 with this model.","type":"invalid_request_error","param":"temperature","code":"unsupported_value"}}"""));
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("the answer"));

        var data = await RunAsync(Config() with
        {
            Provider = LlmProvider.OpenAiCompatible, UsageOutputPath = "$.usage"
        });

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        Assert.Equal(2, _wire.Requests.Count);
        // Two requests went out; the refused one returned no usage and is not billed, so calls is 1.
        Assert.Equal(1, data["usage"]!["calls"]!.GetValue<int>());
        Assert.True(JsonNode.Parse(_wire.Requests[0].Body)!.AsObject().ContainsKey("temperature"));
        Assert.False(JsonNode.Parse(_wire.Requests[1].Body)!.AsObject().ContainsKey("temperature"));
        Assert.Single(Warnings(), w => w.Contains("refused the temperature", StringComparison.Ordinal));
    }

    private const string OpenRouterUrl = "https://openrouter.ai/api/v1";

    /// <summary>The AiConfiguration with the plain endpoint and, when given, the configuration key.</summary>
    private static string WithBaseUrl(string? baseUrl, bool withKey = true, string? providerEndpoint = null)
    {
        var configuration = new JsonObject { ["aiModel"] = "model-test" };
        if (withKey)
        {
            configuration["apiKey"] = ApiKey;
        }

        configuration["baseUrl"] = baseUrl;
        if (providerEndpoint != null)
        {
            configuration["providerEndpoint"] = providerEndpoint;
        }

        return configuration.ToJsonString();
    }

    // The key values are compared, never printed: a failing assertion shows only true/false.
    private static void AssertSent(string expected, string? actual) => Assert.True(expected == actual);

    [Fact]
    public async Task ABaseUrlWithAKey_OpenAiCompatible_PostsThereWithTheConfigurationKeyAsBearer()
    {
        _aiConfiguration = WithBaseUrl(OpenRouterUrl);
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("the answer"));

        var data = await RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible });

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {OpenRouterUrl}/chat/completions", request.Line);
        var authorization = Assert.Single(_wire.Authorizations);
        Assert.NotNull(authorization);
        AssertSent($"Bearer {ApiKey}", authorization);
        var logged = EverythingLogged();
        Assert.Contains($"Provider endpoint {OpenRouterUrl} from the baseUrl of AiConfiguration '{AiConfigName}'",
            logged, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, logged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABaseUrlWithAKey_Anthropic_PostsToItsMessagesPathWithTheConfigurationKey()
    {
        _aiConfiguration = WithBaseUrl(FoundryUrl);
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        await RunAsync(Config());

        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {FoundryUrl}/v1/messages", request.Line);
        Assert.NotNull(request.ApiKey);
        AssertSent(ApiKey, request.ApiKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AnEmptyBaseUrl_KeepsTheProviderDefaultEndpoint(string? baseUrl)
    {
        _aiConfiguration = WithBaseUrl(baseUrl);
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        await RunAsync(Config());

        var request = Assert.Single(_wire.Requests);
        Assert.Equal("POST https://api.anthropic.com/v1/messages", request.Line);
        AssertSent(ApiKey, request.ApiKey);
    }

    [Fact]
    public async Task ProviderEndpointAndBaseUrl_TheSealedEndpointWins_WithOneWarningNamingBoth()
    {
        _aiConfiguration = WithBaseUrl(OpenRouterUrl, providerEndpoint: Sealed(FoundryUrl, SealedKey));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));

        await RunAsync(Config());

        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {FoundryUrl}/v1/messages", request.Line);
        AssertSent(SealedKey, request.ApiKey);
        var warning = Assert.Single(Warnings(), w => w.Contains("sets both", StringComparison.Ordinal));
        Assert.Contains("providerEndpoint and baseUrl: providerEndpoint wins", warning, StringComparison.Ordinal);
        Assert.Contains("baseUrl is ignored", warning, StringComparison.Ordinal);
        var logged = EverythingLogged();
        Assert.DoesNotContain(SealedKey, logged, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, logged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainHttpBaseUrl_FailsWithTheBaseUrlRule_WithoutARequest(bool continueOnError)
    {
        _aiConfiguration = WithBaseUrl("http://example.com");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config() with
        {
            Provider = LlmProvider.OpenAiCompatible,
            ContinueOnError = continueOnError
        }));

        Assert.Empty(_wire.Requests);
        Assert.Contains($"The baseUrl (Endpoint URL) of AiConfiguration '{AiConfigName}' is not valid",
            ex.Message, StringComparison.Ordinal);
        Assert.Contains("the API key would leave the adapter without TLS", ex.Message, StringComparison.Ordinal);
        Assert.Contains("No request was sent.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyPastedIntoTheBaseUrl_FailsWithTheRuleOnly_AndTheValueIsNeverShown()
    {
        const string pastedKey = "sk-pasted-key-without-scheme-0123456789";
        _aiConfiguration = WithBaseUrl(pastedKey);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config() with
        {
            Provider = LlmProvider.OpenAiCompatible
        }));

        Assert.Empty(_wire.Requests);
        Assert.Contains($"The baseUrl (Endpoint URL) of AiConfiguration '{AiConfigName}' is not valid: " +
                        "it is not an absolute URL. No request was sent.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(pastedKey, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(pastedKey, EverythingLogged(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoopbackHttpBaseUrlWithoutAKey_IsKeyless_AndSendsNoAuthorization()
    {
        _aiConfiguration = WithBaseUrl("http://localhost:11434/v1", withKey: false);
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("the answer"));

        var data = await RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible });

        Assert.Equal("the answer", data["out"]!.GetValue<string>());
        Assert.Equal("POST http://localhost:11434/v1/chat/completions", Assert.Single(_wire.Requests).Line);
        Assert.Null(Assert.Single(_wire.Authorizations));
        Assert.DoesNotContain(Warnings(), w => w.Contains("has no ApiKey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProtocolMismatch_FailsOnce_NamingTheProviderOptionAndTheHost()
    {
        // provider Anthropic against an OpenAI-compatible endpoint: the Messages path is not there.
        _aiConfiguration = WithBaseUrl(OpenRouterUrl);
        _wire.Answers.Enqueue((HttpStatusCode.NotFound, """{"error":{"message":"Not Found","code":404}}"""));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config()));

        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {OpenRouterUrl}/v1/messages", request.Line);
        var text = ex.ToString();
        Assert.Contains("The endpoint at openrouter.ai answered HTTP 404 to a request of the Anthropic API",
            text, StringComparison.Ordinal);
        Assert.Contains("The node option 'provider' (Anthropic)", text, StringComparison.Ordinal);
        Assert.Contains("set provider: OpenAiCompatible", text, StringComparison.Ordinal);
        Assert.Contains("Also check the path of the AiConfiguration's Endpoint URL", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWrongEndpointPath_FailsOnce_NamingThePathHint()
    {
        // provider OpenAiCompatible against an endpoint URL without its /v1: the completions path is not there.
        _aiConfiguration = WithBaseUrl("https://openrouter.ai/api");
        _wire.Answers.Enqueue((HttpStatusCode.NotFound, """{"error":{"message":"Not Found","code":404}}"""));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible }));

        Assert.Single(_wire.Requests);
        var text = ex.ToString();
        Assert.Contains("answered HTTP 404 to a request of the OpenAiCompatible API", text, StringComparison.Ordinal);
        Assert.Contains("The node option 'provider' (OpenAiCompatible)", text, StringComparison.Ordinal);
        Assert.Contains("Also check the path of the AiConfiguration's Endpoint URL", text, StringComparison.Ordinal);
        Assert.Contains("usually ends in /v1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LlmProvider.OpenAiCompatible,
        """{"error":{"message":"The model `modl-test` does not exist","type":"invalid_request_error","code":"model_not_found"}}""",
        "model_not_found")]
    [InlineData(LlmProvider.Anthropic,
        """{"type":"error","error":{"type":"not_found_error","message":"model: modl-test"}}""",
        "model: modl-test")]
    [InlineData(LlmProvider.OpenAiCompatible,
        """{"error":"model \"modl-test\" not found, try pulling it first"}""",
        "modl-test")]
    [InlineData(LlmProvider.OpenAiCompatible,
        """{"error":{"message":"model \"modl-test\" not found, try pulling it first","type":"api_error","param":null,"code":null}}""",
        "modl-test")]
    public async Task AnUnknownModel_Is404WithoutTheProviderMismatchHint_AndKeepsTheProviderAnswer(
        LlmProvider provider, string answer, string cause)
    {
        _aiConfiguration = WithBaseUrl(OpenRouterUrl);
        _wire.Answers.Enqueue((HttpStatusCode.NotFound, answer));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Config() with { Provider = provider }));

        Assert.Single(_wire.Requests);
        var text = ex.ToString();
        Assert.Contains(cause, text, StringComparison.Ordinal);
        Assert.DoesNotContain("The node option 'provider'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("usually ends in /v1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
    }

    [Theory]
    // A gateway's 404 page at a host that names models: the host and the page text say "model" and "not found",
    // but no provider envelope does, so it stays a mismatch.
    [InlineData("https://models.example.com/v1", HttpStatusCode.NotFound,
        "<html><body>404 Not Found</body></html>")]
    [InlineData("https://models.example.com/v1", HttpStatusCode.NotFound,
        "<html><body>The requested model endpoint was not found</body></html>")]
    // An envelope that only mentions a model in free text is no unknown-model answer.
    [InlineData("https://models.example.com/v1", HttpStatusCode.NotFound,
        """{"error":{"message":"Route /models/v1/chat/completions not found","type":"invalid_request_error"}}""")]
    // The exemption holds for a 404 only; a 405 stays a mismatch whatever its answer says.
    [InlineData(OpenRouterUrl, HttpStatusCode.MethodNotAllowed,
        """{"error":{"message":"The model `modl-test` does not exist","type":"invalid_request_error","code":"model_not_found"}}""")]
    public async Task ANotFoundWithoutAnUnknownModelEnvelope_KeepsTheProviderMismatchHint(string baseUrl,
        HttpStatusCode status, string answer)
    {
        _aiConfiguration = WithBaseUrl(baseUrl);
        _wire.Answers.Enqueue((status, answer));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible }));

        Assert.Single(_wire.Requests);
        var text = ex.ToString();
        Assert.Contains("The node option 'provider' (OpenAiCompatible)", text, StringComparison.Ordinal);
        Assert.Contains("usually ends in /v1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":"model_not_found","message":"x"}}""", true)]
    [InlineData(HttpStatusCode.NotFound, """{"type":"error","error":{"type":"not_found_error","message":"model: x"}}""", true)]
    [InlineData(HttpStatusCode.NotFound, """{"error":"model \"x\" not found, try pulling it first"}""", true)]
    [InlineData(HttpStatusCode.NotFound, """{"error":"model 'x' not found"}""", true)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"model \"x\" not found","type":"api_error"}}""", true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, """{"error":{"code":"model_not_found","message":"x"}}""", false)]
    [InlineData(HttpStatusCode.NotFound, """{"type":"error","error":{"type":"not_found_error","message":"Not Found"}}""", false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"Not Found","code":404}}""", false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":"the model endpoint was not found"}""", false)]
    [InlineData(HttpStatusCode.NotFound, "<html>model not found</html>", false)]
    [InlineData(HttpStatusCode.NotFound, "", false)]
    [InlineData(HttpStatusCode.NotFound, null, false)]
    public void NamesAnUnknownModel_ReadsOnlyTheProviderEnvelopeOfA404(HttpStatusCode status, string? body,
        bool expected)
    {
        Assert.Equal(expected, LlmProviderMismatchChatClient.NamesAnUnknownModel(status, body));
    }

    [Fact]
    public async Task AnEmptyAnswer_NamesTheModelAndTheProvider_NotClaude()
    {
        _aiConfiguration = WithBaseUrl(OpenRouterUrl);
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer(""));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Config() with { Provider = LlmProvider.OpenAiCompatible }));

        var text = ex.ToString();
        Assert.Contains("Empty response from the model 'model-test' (provider OpenAiCompatible)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("from Claude", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Claude response", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnthropicAiQuery_IgnoresTheBaseUrl_AndKeepsTheAnthropicDefaultEndpoint()
    {
        _aiConfiguration = WithBaseUrl(OpenRouterUrl);
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("the answer"));
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_wire, false));
        var config = new AnthropicAiQueryNodeConfiguration
        {
            ApiKeyConfigurationName = AiConfigName,
            Model = "claude-test",
            Question = "What is it about?",
            Path = "$.text",
            TargetPath = "$.out",
            ResponseFormat = "text"
        };

        using var document = JsonDocument.Parse("""{"text":"some content"}""");
        using var dataContext = new DataContextImpl(document.RootElement);
        var nodeContext = NodeContext.CreateRootNodeContext(new ServiceCollection().BuildServiceProvider(),
                _logger, dataContext)
            .RegisterChildNode("AnthropicAiQueryNode", 0, config, dataContext);
        var node = new AnthropicAiQueryNode(A.Fake<NodeDelegate>(), _etlContext, factory,
            A.Fake<IServiceAccountTokenService>());
        await node.ProcessObjectAsync(dataContext, nodeContext);

        var request = Assert.Single(_wire.Requests);
        Assert.Equal("POST https://api.anthropic.com/v1/messages", request.Line);
        AssertSent(ApiKey, request.ApiKey);
    }

    /// <summary>The provider: answers from a script and keeps every request.</summary>
    internal sealed class ProviderWire : HttpMessageHandler
    {
        public Queue<(HttpStatusCode Status, string Body)> Answers { get; } = new();
        public List<(string Line, string? ApiKey, string Body)> Requests { get; } = [];
        public List<string?> Authorizations { get; } = [];

        public static (HttpStatusCode, string) OpenAiTextAnswer(string text) =>
            (HttpStatusCode.OK, new JsonObject
            {
                ["id"] = "c1",
                ["object"] = "chat.completion",
                ["created"] = 1,
                ["model"] = "gpt-test",
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
                    ["finish_reason"] = "stop"
                })
            }.ToJsonString());

        public static (HttpStatusCode, string) TextAnswer(string text) =>
            (HttpStatusCode.OK, new JsonObject
            {
                ["stop_reason"] = "end_turn",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text })
            }.ToJsonString());

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(($"{request.Method} {request.RequestUri}",
                request.Headers.TryGetValues("x-api-key", out var keys) ? string.Join(", ", keys) : null, body));
            Authorizations.Add(request.Headers.TryGetValues("Authorization", out var authorization)
                ? string.Join(", ", authorization)
                : null);
            var (status, answer) = Answers.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json")
            };
        }
    }
}
