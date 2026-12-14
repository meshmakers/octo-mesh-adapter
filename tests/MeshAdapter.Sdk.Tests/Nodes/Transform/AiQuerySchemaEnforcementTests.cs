using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Configuration;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;
using ProviderWire = MeshAdapter.Sdk.Tests.Nodes.Transform.LlmQueryNodeTests.ProviderWire;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     <c>schemaEnforcement</c> of <c>AnthropicAiQuery@1</c> and <c>LlmQuery@1</c>: the option and its
///     default, validate-only (no schema to the provider, client-side repair and validation as before) and the
///     automatic validate-only of the Anthropic Messages API for a schema over its documented limits. Every request
///     is captured on the wire.
/// </summary>
public class AiQuerySchemaEnforcementTests
{
    private const string AiConfigName = "ai";
    private const string ApiKey = "test-key-schema-0001";
    private const string OpenAiUrl = "https://openrouter.ai/api/v1";

    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly IGlobalConfiguration _configuration = A.Fake<IGlobalConfiguration>();
    private readonly IPipelineLogger _logger = A.Fake<IPipelineLogger>();
    private readonly ProviderWire _wire = new();
    private string _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"claude-test"}""";

    public AiQuerySchemaEnforcementTests()
    {
        A.CallTo(() => _etlContext.TenantId).Returns("testTenant");
        A.CallTo(() => _etlContext.TenantRepository).Returns(A.Fake<ITenantRepository>());
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(_configuration);
        A.CallTo(() => _etlContext.VerifiedPrincipal).Returns(null);
        A.CallTo(() => _configuration.IsDefined(AiConfigName)).Returns(true);
        A.CallTo(() => _configuration.GetRawJson(AiConfigName)).ReturnsLazily(() => _aiConfiguration);
    }

    // ---- Schemas ----

    /// <summary>An object schema with <paramref name="optional" /> optional string properties p0..pN-1.</summary>
    private static string OptionalSchema(int optional) =>
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(Enumerable.Range(0, optional)
                .Select(i => KeyValuePair.Create($"p{i}", (JsonNode?)new JsonObject { ["type"] = "string" }))),
            ["required"] = new JsonArray()
        }.ToJsonString();

    /// <summary>An object schema with <paramref name="union" /> required properties of type string or null.</summary>
    private static string UnionSchema(int union) =>
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(Enumerable.Range(0, union)
                .Select(i => KeyValuePair.Create($"u{i}",
                    (JsonNode?)new JsonObject { ["type"] = new JsonArray("string", "null") }))),
            ["required"] = new JsonArray(Enumerable.Range(0, union).Select(i => (JsonNode?)$"u{i}").ToArray())
        }.ToJsonString();

    private static string UnionAnswer(int union) =>
        new JsonObject(Enumerable.Range(0, union).Select(i => KeyValuePair.Create($"u{i}", (JsonNode?)null)))
            .ToJsonString();

    // ---- The limit check, a pure function over the prepared API schema ----

    private static SchemaComplexity Count(string schema) =>
        AnthropicSchemaLimits.Count(AiJsonSchemaResponseProcessor.BuildApiSchema(schema));

    [Theory]
    [InlineData(24, false)]
    [InlineData(25, true)]
    [InlineData(31, true)]
    public void OptionalProperties_OverTwentyFour_ExceedTheLimit(int optional, bool exceeds)
    {
        var complexity = Count(OptionalSchema(optional));

        Assert.Equal(new SchemaComplexity(optional, 0), complexity);
        Assert.Equal(exceeds, AnthropicSchemaLimits.Exceeds(complexity));
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(17, true)]
    public void UnionTypedProperties_OverSixteen_ExceedTheLimit(int union, bool exceeds)
    {
        var complexity = Count(UnionSchema(union));

        Assert.Equal(new SchemaComplexity(0, union), complexity);
        Assert.Equal(exceeds, AnthropicSchemaLimits.Exceeds(complexity));
    }

    [Fact]
    public void TheCount_CoversEveryObjectSchema_NestedItemsAndDefs_AndOnlyPropertiesNotRequired()
    {
        const string schema = """
            {
              "type": "object",
              "properties": {
                "a": { "type": "string" },
                "b": { "anyOf": [ { "type": "string" }, { "type": "null" } ] },
                "properties": { "type": "object", "properties": { "x": { "type": ["integer", "null"] } } },
                "items": { "type": "array", "items": { "$ref": "#/$defs/line" } }
              },
              "required": ["a", "b"],
              "$defs": {
                "line": {
                  "type": "object",
                  "properties": { "n": { "type": "number" }, "t": { "type": "string" } },
                  "required": ["n"]
                }
              }
            }
            """;

        // optional: "properties" and "items" at the root, "x" in the nested object, "t" in $defs/line
        // union: "b" (anyOf) and "x" (type array)
        Assert.Equal(new SchemaComplexity(4, 2), Count(schema));
    }

    [Fact]
    public void ASchemaWithoutObjects_CountsNothing()
    {
        Assert.Equal(new SchemaComplexity(0, 0), Count("""{"type":"array","items":{"type":"string"}}"""));
    }

    // ---- The option (AC1 default, AC6 invalid value) ----

    [Fact]
    public void TheDefault_IsProvider_OnBothNodes_AndMapsToTheEngine()
    {
        Assert.Equal("provider", new AnthropicAiQueryNodeConfiguration().SchemaEnforcement);
        Assert.Equal("provider", new LlmQueryNodeConfiguration().SchemaEnforcement);
        Assert.Equal(LlmSchemaEnforcement.Provider,
            AnthropicAiQueryNode.ToOptions(new AnthropicAiQueryNodeConfiguration()).SchemaEnforcement);
        Assert.Equal(LlmSchemaEnforcement.Provider,
            LlmQueryNode.ToOptions(new LlmQueryNodeConfiguration()).SchemaEnforcement);
    }

    [Fact]
    public void TheAnthropicMessagesApi_IsKnownToTheEngine_OnlyForAnthropic()
    {
        Assert.True(AnthropicAiQueryNode.ToOptions(new AnthropicAiQueryNodeConfiguration()).UsesAnthropicMessagesApi);
        Assert.True(LlmQueryNode.ToOptions(new LlmQueryNodeConfiguration()).UsesAnthropicMessagesApi);
        Assert.False(LlmQueryNode.ToOptions(new LlmQueryNodeConfiguration { Provider = LlmProvider.OpenAiCompatible })
            .UsesAnthropicMessagesApi);
    }

    [Theory]
    [InlineData("validateOnly", "validateOnly")]
    [InlineData("VALIDATEONLY", "validateOnly")]
    [InlineData("Provider", "provider")]
    [InlineData(null, "provider")]
    public void TheValue_IsReadIgnoringCase(string? value, string expected)
    {
        Assert.Equal(expected, new AnthropicAiQueryNodeConfiguration { SchemaEnforcement = value! }.SchemaEnforcement);
        Assert.Equal(expected, new LlmQueryNodeConfiguration { SchemaEnforcement = value! }.SchemaEnforcement);
    }

    [Theory]
    [InlineData("AnthropicAiQuery@1", "schemaEnforcement: validateOnly", "validateOnly")]
    [InlineData("LlmQuery@1", "schemaEnforcement: validateOnly", "validateOnly")]
    [InlineData("LlmQuery@1", "", "provider")]
    public async Task ThePipeline_IsReadWithTheValue(string type, string line, string expected)
    {
        var root = await Serializer().DeserializeAsync($"""
                                                        transformations:
                                                          - type: {type}
                                                            {line}
                                                        """);

        var config = Assert.Single(root.Transformations!);
        var value = config switch
        {
            AnthropicAiQueryNodeConfiguration anthropic => anthropic.SchemaEnforcement,
            LlmQueryNodeConfiguration llm => llm.SchemaEnforcement,
            _ => throw new InvalidOperationException(config.GetType().Name)
        };
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("AnthropicAiQuery@1")]
    [InlineData("LlmQuery@1")]
    public async Task AnUnknownValue_FailsWhenThePipelineIsRead_ListingTheAllowedValues(string type)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Serializer().DeserializeAsync($"""
            transformations:
              - type: {type}
                schemaEnforcement: strict
            """));

        var text = ex.ToString();
        Assert.Contains("Unknown schemaEnforcement 'strict'. Use one of: provider, validateOnly.", text,
            StringComparison.Ordinal);
    }

    // ---- AnthropicAiQuery@1 on the wire ----

    private AnthropicAiQueryNodeConfiguration AnthropicConfig(string schema, string? enforcement = null,
        int repairs = 1, bool continueOnError = false)
    {
        var config = new AnthropicAiQueryNodeConfiguration
        {
            ApiKeyConfigurationName = AiConfigName,
            Model = "claude-test",
            Question = "ORIGINAL QUESTION",
            Path = "$.text",
            TargetPath = "$.out",
            JsonSchema = schema,
            MaxJsonRepairAttempts = repairs,
            ContinueOnError = continueOnError
        };
        if (enforcement != null)
        {
            config.SchemaEnforcement = enforcement;
        }

        return config;
    }

    private async Task<JsonNode> RunAsync(SourceTargetPathNodeConfiguration config)
    {
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_wire, false));

        using var document = JsonDocument.Parse("""{"text":"ORIGINAL SOURCE DOCUMENT TEXT"}""");
        using var dataContext = new DataContextImpl(document.RootElement);
        var nodeContext = NodeContext.CreateRootNodeContext(new ServiceCollection().BuildServiceProvider(),
                _logger, dataContext)
            .RegisterChildNode("AiQueryNode", 0, config, dataContext);

        IPipelineNode node = config is LlmQueryNodeConfiguration
            ? new LlmQueryNode(A.Fake<NodeDelegate>(), _etlContext, factory, A.Fake<IServiceAccountTokenService>())
            : new AnthropicAiQueryNode(A.Fake<NodeDelegate>(), _etlContext, factory,
                A.Fake<IServiceAccountTokenService>());
        await node.ProcessObjectAsync(dataContext, nodeContext);
        return dataContext.Get<JsonNode>("$")!.DeepClone();
    }

    private List<JsonNode> Bodies() => _wire.Requests.Select(r => JsonNode.Parse(r.Body)!).ToList();

    /// <summary>Every Info line of the run that names the Anthropic limits.</summary>
    private List<string> LimitInfoLines() =>
        Fake.GetCalls(_logger)
            .Where(c => c.Method.Name.Contains("Info", StringComparison.Ordinal))
            .SelectMany(c => c.Arguments.OfType<string>())
            .Where(text => text.Contains("the Anthropic Messages API compiles at most", StringComparison.Ordinal))
            .ToList();

    private string EverythingLogged() =>
        string.Join("\n", Fake.GetCalls(_logger).SelectMany(c => c.Arguments)
            .SelectMany(a => a is object?[] values ? values : new[] { a }).Select(a => a?.ToString()));

    [Fact]
    public async Task Ac1_Anthropic_WithoutTheOption_SendsTheSchemaAsOutputConfig_AsBefore()
    {
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":"a"}"""));

        var data = await RunAsync(AnthropicConfig(OptionalSchema(3)));

        var body = Assert.Single(Bodies());
        Assert.Equal("json_schema", body["output_config"]!["format"]!["type"]!.GetValue<string>());
        Assert.Equal("a", data["out"]!["p0"]!.GetValue<string>());
        Assert.Empty(LimitInfoLines());
    }

    [Fact]
    public async Task Ac2_Anthropic_ValidateOnly_SendsNoOutputConfig_InTheInitialAndTheRepairCall_AndWritesTheAnswer()
    {
        // The first answer violates the schema (p0 is a number), the repair call answers validly.
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":5}"""));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":"repaired"}"""));

        var data = await RunAsync(AnthropicConfig(OptionalSchema(31), LlmSchemaEnforcement.ValidateOnly));

        var bodies = Bodies();
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body => Assert.Null(body["output_config"]));
        // The schema still reaches the model in the prompt; the repair call never resends the source.
        Assert.Contains("p30", bodies[0].ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ORIGINAL SOURCE DOCUMENT TEXT", bodies[1].ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("repaired", data["out"]!["p0"]!.GetValue<string>());
        // An explicit validateOnly is no fallback: no limit line.
        Assert.Empty(LimitInfoLines());
    }

    [Fact]
    public async Task Ac3_ValidateOnly_AnUnescapedQuoteAfterAGermanOpeningQuote_IsRepairedWithoutARepairCall()
    {
        // OCR text with German typographic quotes: the model closes „Muster with a plain, unescaped quote.
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("{\"p0\":\"Firma „Muster\" GmbH\",\"p1\":\"Linz\"}"));

        var data = await RunAsync(AnthropicConfig(OptionalSchema(31), LlmSchemaEnforcement.ValidateOnly));

        var body = Assert.Single(Bodies());
        Assert.Null(body["output_config"]);
        Assert.Equal("Firma „Muster\" GmbH", data["out"]!["p0"]!.GetValue<string>());
        Assert.Equal("Linz", data["out"]!["p1"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ac4_ValidateOnly_AnAnswerThatStaysInvalid_FailsAfterMaxRepairCalls_NamingTheJsonPath()
    {
        for (var i = 0; i < 3; i++)
        {
            _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":5}"""));
        }

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(AnthropicConfig(OptionalSchema(31), LlmSchemaEnforcement.ValidateOnly, repairs: 2)));

        Assert.Contains("does not satisfy the configured jsonSchema after 2 repair call(s)", ex.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("$.p0", ex.ToString(), StringComparison.Ordinal);
        var bodies = Bodies();
        Assert.Equal(3, bodies.Count); // original + maxJsonRepairAttempts
        Assert.All(bodies, body => Assert.Null(body["output_config"]));
    }

    [Fact]
    public async Task Ac4_ValidateOnly_ContinueOnError_LogsTheViolation_AndWritesNothing()
    {
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":5}"""));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":5}"""));

        var data = await RunAsync(AnthropicConfig(OptionalSchema(31), LlmSchemaEnforcement.ValidateOnly,
            continueOnError: true));

        Assert.Equal(2, _wire.Requests.Count);
        Assert.Null(data["out"]);
        Assert.Contains("$.p0", EverythingLogged(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(25, 0)]
    [InlineData(0, 17)]
    public async Task Ac5_Anthropic_Provider_ASchemaOverTheLimits_RunsValidateOnly_WithOneInfoLine(int optional,
        int union)
    {
        var schema = optional > 0 ? OptionalSchema(optional) : UnionSchema(union);
        // Invalid first, so the repair call is checked as well.
        _wire.Answers.Enqueue(ProviderWire.TextAnswer(optional > 0 ? """{"p0":5}""" : """{"u0":5}"""));
        _wire.Answers.Enqueue(ProviderWire.TextAnswer(optional > 0 ? """{"p0":"ok"}""" : UnionAnswer(union)));

        var data = await RunAsync(AnthropicConfig(schema));

        var bodies = Bodies();
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body => Assert.Null(body["output_config"]));
        Assert.NotNull(data["out"]);
        var line = Assert.Single(LimitInfoLines());
        Assert.Contains($"jsonSchema has {optional} optional and {union} union-typed properties", line,
            StringComparison.Ordinal);
        Assert.Contains("at most 24 optional and 16 union-typed properties", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(24, 0)]
    [InlineData(0, 16)]
    public async Task Ac5_Anthropic_Provider_ASchemaAtTheLimits_StillSendsOutputConfig(int optional, int union)
    {
        var schema = optional > 0 ? OptionalSchema(optional) : UnionSchema(union);
        _wire.Answers.Enqueue(ProviderWire.TextAnswer(optional > 0 ? """{"p0":"ok"}""" : UnionAnswer(union)));

        await RunAsync(AnthropicConfig(schema));

        Assert.NotNull(Assert.Single(Bodies())["output_config"]);
        Assert.Empty(LimitInfoLines());
    }

    // ---- LlmQuery@1 on the wire ----

    private static LlmQueryNodeConfiguration LlmConfig(string schema, LlmProvider provider,
        string? enforcement = null) => new()
    {
        Provider = provider,
        ApiKeyConfigurationName = AiConfigName,
        Question = "ORIGINAL QUESTION",
        Path = "$.text",
        TargetPath = "$.out",
        JsonSchema = schema,
        SchemaEnforcement = enforcement!
    };

    private void UseOpenAiCompatibleEndpoint() =>
        _aiConfiguration = $$"""{"apiKey":"{{ApiKey}}","aiModel":"model-test","baseUrl":"{{OpenAiUrl}}"}""";

    [Fact]
    public async Task Ac1_OpenAiCompatible_WithoutTheOption_SendsTheSchemaAsResponseFormat_AsBefore()
    {
        UseOpenAiCompatibleEndpoint();
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("""{"p0":"a"}"""));

        await RunAsync(LlmConfig(OptionalSchema(3), LlmProvider.OpenAiCompatible));

        var body = Assert.Single(Bodies());
        Assert.Equal("json_schema", body["response_format"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ac2_OpenAiCompatible_ValidateOnly_SendsNoResponseFormat_InTheInitialAndTheRepairCall()
    {
        UseOpenAiCompatibleEndpoint();
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("""{"p0":5}"""));
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("""{"p0":"repaired"}"""));

        var data = await RunAsync(LlmConfig(OptionalSchema(31), LlmProvider.OpenAiCompatible,
            LlmSchemaEnforcement.ValidateOnly));

        var bodies = Bodies();
        Assert.Equal(2, bodies.Count);
        Assert.All(bodies, body => Assert.Null(body["response_format"]));
        Assert.Equal("repaired", data["out"]!["p0"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ac5_OpenAiCompatible_Provider_ASchemaOverTheAnthropicLimits_IsStillSent()
    {
        // The automatic validate-only is the Anthropic Messages API's; other providers keep their schema.
        UseOpenAiCompatibleEndpoint();
        _wire.Answers.Enqueue(ProviderWire.OpenAiTextAnswer("""{"p0":"a"}"""));

        await RunAsync(LlmConfig(OptionalSchema(25), LlmProvider.OpenAiCompatible));

        Assert.NotNull(Assert.Single(Bodies())["response_format"]);
        Assert.Empty(LimitInfoLines());
    }

    [Fact]
    public async Task Ac5_LlmQueryAnthropic_Provider_ASchemaOverTheLimits_RunsValidateOnly()
    {
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":"a"}"""));

        var data = await RunAsync(LlmConfig(OptionalSchema(25), LlmProvider.Anthropic));

        Assert.Null(Assert.Single(Bodies())["output_config"]);
        Assert.Single(LimitInfoLines());
        Assert.Equal("a", data["out"]!["p0"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ac2_LlmQueryAnthropic_ValidateOnly_SendsNoOutputConfig()
    {
        _wire.Answers.Enqueue(ProviderWire.TextAnswer("""{"p0":"a"}"""));

        await RunAsync(LlmConfig(OptionalSchema(3), LlmProvider.Anthropic, LlmSchemaEnforcement.ValidateOnly));

        Assert.Null(Assert.Single(Bodies())["output_config"]);
    }

    private static IPipelineConfigurationSerializer Serializer()
    {
        var services = new ServiceCollection();
        services.AddDataPipelineSerializer().AddMeshDataPipelineNodes();
        return services.BuildServiceProvider().GetRequiredService<IPipelineConfigurationSerializer>();
    }
}
