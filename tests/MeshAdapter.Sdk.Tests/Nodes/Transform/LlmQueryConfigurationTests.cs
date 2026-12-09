using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.MeshAdapter.Nodes.Configuration;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     The configuration of <c>LlmQuery@1</c>: its defaults, the rules its setters enforce when the pipeline
///     definition is read, and its shape in the pipeline JSON schema.
/// </summary>
[Collection(PipelineSchemaCollection.Name)]
public class LlmQueryConfigurationTests(PipelineSchemaFixture schema)
{
    [Fact]
    public void Defaults()
    {
        var config = new LlmQueryNodeConfiguration();

        Assert.Equal(LlmProvider.Anthropic, config.Provider);
        Assert.Null(config.Temperature);
        Assert.Equal(4096, config.MaxTokens);
        Assert.Equal(string.Empty, config.JsonFormatSample);
        Assert.Equal("json", config.ResponseFormat);
        Assert.Equal(10, config.MaxToolRounds);
        Assert.Equal(50_000, config.MaxToolResultChars);
        Assert.Equal(1, config.MaxJsonRepairAttempts);
        Assert.Equal(NodeExecutionIdentity.ServiceAccount, config.Identity);
        Assert.Null(config.Question);
        Assert.Null(config.SystemPrompt);
    }

    [Theory]
    // lifted from the prototype's rule: clear text only on loopback
    [InlineData("http://llm.example.com/v1", false)]
    [InlineData("http://localhost:11434/v1", true)]
    [InlineData("http://127.0.0.1:11434/v1", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("https://llm.example.com/v1", true)]
    [InlineData("https://my-resource.services.ai.azure.com/anthropic", true)]
    [InlineData("https://my-resource.services.ai.azure.com/anthropic/", true)]
    // added: what the key must not travel to or with
    [InlineData("/v1/messages", false)]
    [InlineData("api.anthropic.com", false)]
    [InlineData("ftp://llm.example.com", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("https://user:secret@llm.example.com", false)]
    [InlineData("https://llm.example.com/v1?key=secret", false)]
    [InlineData("https://llm.example.com/v1#frag", false)]
    [InlineData("https://llm.example.com/v1?", false)]
    public void TheBaseUrlRule(string baseUrl, bool accepted)
    {
        if (accepted)
        {
            Assert.NotNull(LlmBaseUrl.Parse(baseUrl));
            return;
        }

        Assert.StartsWith("baseUrl", Assert.Throws<ArgumentException>(() => LlmBaseUrl.Parse(baseUrl)).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://user:secret@llm.example.com")]
    [InlineData("https://llm.example.com/v1?key=secret")]
    [InlineData("http://llm.example.com/v1#secret")]
    public void ARefusedBaseUrl_ThatMayHoldACredential_IsNotRepeatedInTheMessage(string baseUrl)
    {
        var ex = Assert.Throws<ArgumentException>(() => LlmBaseUrl.Parse(baseUrl));

        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("test-key-pasted-here")]
    [InlineData("http://remote.example.test/test-key-pasted-here")]
    [InlineData("https://user:test-key-pasted-here@llm.example.test")]
    public void TheRuleWithoutTheValue_NamesNoPartOfTheValue(string baseUrl)
    {
        Assert.False(LlmBaseUrl.TryParse(baseUrl, out var uri, out var rule));
        Assert.Null(uri);
        Assert.False(string.IsNullOrEmpty(rule));
        Assert.DoesNotContain("test-key", rule, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void AnEmptyBaseUrl_IsTheDefaultEndpoint(string? baseUrl)
    {
        Assert.Null(LlmBaseUrl.Parse(baseUrl));
    }

    [Theory]
    [InlineData("json", true)]
    [InlineData("text", true)]
    [InlineData("JSON", true)]
    [InlineData("Text", true)]
    [InlineData("jsno", false)]
    [InlineData("", false)]
    [InlineData("xml", false)]
    public void ResponseFormat_IsJsonOrText(string value, bool accepted)
    {
        var config = new LlmQueryNodeConfiguration();

        if (accepted)
        {
            config.ResponseFormat = value;
            Assert.Equal(value, config.ResponseFormat);
        }
        else
        {
            Assert.Contains("responseFormat", Assert.Throws<ArgumentException>(() => config.ResponseFormat = value).Message,
                StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(50_000, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void MaxToolResultChars_IsAtLeastOne(int value, bool accepted)
    {
        var config = new LlmQueryNodeConfiguration();

        if (accepted)
        {
            config.MaxToolResultChars = value;
            Assert.Equal(value, config.MaxToolResultChars);
        }
        else
        {
            Assert.Contains("maxToolResultChars", Assert.Throws<ArgumentException>(() => config.MaxToolResultChars = value).Message,
                StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(0.7, true)]
    [InlineData(1.0, true)]
    [InlineData(1.5, true)]
    [InlineData(2.0, true)]
    [InlineData(-0.1, false)]
    [InlineData(2.1, false)]
    [InlineData(double.NaN, false)]
    public void Temperature_IsBetweenZeroAndTwo(double value, bool accepted)
    {
        var config = new LlmQueryNodeConfiguration();

        if (accepted)
        {
            config.Temperature = value;
            Assert.Equal(value, config.Temperature);
        }
        else
        {
            Assert.Contains("temperature", Assert.Throws<ArgumentException>(() => config.Temperature = value).Message,
                StringComparison.Ordinal);
            Assert.Null(config.Temperature);
        }
    }

    [Fact]
    public void AnUndefinedProvider_IsRefused()
    {
        Assert.Contains("provider",
            Assert.Throws<ArgumentException>(() => new LlmQueryNodeConfiguration { Provider = (LlmProvider)7 })
                .Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUndefinedKeySource_IsRefused_AndTheDefinedValuesAreKept()
    {
        Assert.Contains("keySource",
            Assert.Throws<ArgumentException>(() => new LlmQueryNodeConfiguration { KeySource = (LlmKeySource)2 })
                .Message, StringComparison.Ordinal);
        Assert.Equal(LlmKeySource.Configured, new LlmQueryNodeConfiguration().KeySource);
        Assert.Equal(LlmKeySource.Central, new LlmQueryNodeConfiguration { KeySource = LlmKeySource.Central }.KeySource);
        Assert.Equal(LlmKeySource.Configured,
            new LlmQueryNodeConfiguration { KeySource = LlmKeySource.Configured }.KeySource);
    }

    [Fact]
    public async Task AFullPipeline_IsReadWithEveryValueAsWritten()
    {
        var root = await Serializer().DeserializeAsync("""
            transformations:
              - type: LlmQuery@1
                provider: Anthropic
                apiKeyConfigurationName: foundry-claude
                model: claude-haiku-5-5
                promptTemplateName: knowledge-ingest
                question: Summarise.
                systemPrompt: Be brief.
                path: $.document.text
                dataPaths: [$.document.meta]
                conversationHistoryPath: $.input.history
                maxTokens: 2048
                temperature: 0.2
                responseFormat: text
                maxJsonRepairAttempts: 2
                usageOutputPath: $.usage
                cacheSource: true
                mcpServerUrl: https://mcp.example
                mcpServiceAccountConfigName: McpServiceAccount
                identity: Caller
                mcpToolNames: [query_entities]
                maxToolRounds: 4
                maxToolResultChars: 1000
                continueOnError: true
                targetPath: $.ai.result
            """);

        var config = Assert.IsType<LlmQueryNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal(LlmProvider.Anthropic, config.Provider);
        Assert.Equal("foundry-claude", config.ApiKeyConfigurationName);
        Assert.Equal("claude-haiku-5-5", config.Model);
        Assert.Equal(0.2, config.Temperature);
        Assert.Equal("text", config.ResponseFormat);
        Assert.Equal(NodeExecutionIdentity.Caller, config.Identity);
        Assert.Equal(1000, config.MaxToolResultChars);
        Assert.Equal(4, config.MaxToolRounds);
        Assert.Equal(["query_entities"], config.McpToolNames!);
    }

    [Fact]
    public async Task McpConfigurationNames_AreReadAsAList()
    {
        var root = await Serializer().DeserializeAsync("""
            transformations:
              - type: LlmQuery@1
                apiKeyConfigurationName: claude
                mcpConfigurationNames: [octo-mcp, docs-mcp]
                mcpToolNames: [search]
            """);

        var config = Assert.IsType<LlmQueryNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Equal(["octo-mcp", "docs-mcp"], config.McpConfigurationNames!);
        Assert.Equal(["search"], config.McpToolNames!);
    }

    [Fact]
    public async Task ExplicitNulls_AreTheDefaults()
    {
        var root = await Serializer().DeserializeAsync("""
            transformations:
              - type: LlmQuery@1
                temperature: ~
                responseFormat: ~
                maxToolResultChars: ~
            """);

        var config = Assert.IsType<LlmQueryNodeConfiguration>(Assert.Single(root.Transformations!));
        Assert.Null(config.Temperature);
        Assert.Equal("json", config.ResponseFormat);
        Assert.Equal(50_000, config.MaxToolResultChars);
    }

    [Theory]
    [InlineData("provider: OpenAiCompatible", LlmProvider.OpenAiCompatible)]
    [InlineData("provider: Anthropic", LlmProvider.Anthropic)]
    [InlineData("", LlmProvider.Anthropic)]
    public async Task TheProvider_IsReadByName_AndAnthropicIsTheDefault(string line, LlmProvider expected)
    {
        var yaml = $"""
                    transformations:
                      - type: LlmQuery@1
                        apiKeyConfigurationName: ai
                        {line}
                    """;

        var root = await Serializer().DeserializeAsync(yaml);

        Assert.Equal(expected, Assert.IsType<LlmQueryNodeConfiguration>(Assert.Single(root.Transformations!)).Provider);
        // The numbers are part of stored pipelines: Anthropic stays 0.
        Assert.Equal(0, (int)LlmProvider.Anthropic);
        Assert.Equal(1, (int)LlmProvider.OpenAiCompatible);
    }

    [Theory]
    [InlineData("responseFormat: jsno", "responseFormat")]
    [InlineData("maxToolResultChars: 0", "maxToolResultChars")]
    [InlineData("temperature: 2.5", "temperature")]
    [InlineData("provider: OpenAi", "OpenAi")]
    public async Task ARefusedValue_FailsWhenThePipelineIsRead_NamingIt(string line, string named)
    {
        var yaml = $"""
                    transformations:
                      - type: LlmQuery@1
                        {line}
                    """;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Serializer().DeserializeAsync(yaml));

        Assert.Contains(named, ex.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("apiKey: sk-inline")]
    [InlineData("baseUrl: https://my-resource.services.ai.azure.com/anthropic")]
    [InlineData("mcpDelegateToCaller: true")]
    [InlineData("topP: 0.9")]
    public async Task OptionsTheNodeDoesNotHave_AreRefused(string line)
    {
        var yaml = $"""
                    transformations:
                      - type: LlmQuery@1
                        {line}
                    """;

        await Assert.ThrowsAsync<PipelineSerializationException>(() => Serializer().DeserializeAsync(yaml));
    }

    [Fact]
    public void Schema_HasProviderAndAnOptionalTemperature_ButNoInlineKeyAndNoBaseUrl()
    {
        var node = schema.NodeSchema("LlmQuery@1");
        var properties = node["properties"]!.AsObject();

        foreach (var expected in new[]
                 {
                     "provider", "apiKeyConfigurationName", "model", "temperature", "responseFormat",
                     "jsonSchema", "identity", "mcpServerUrl", "mcpToolNames", "maxToolResultChars", "usageOutputPath"
                 })
        {
            Assert.True(properties.ContainsKey(expected), expected);
        }

        Assert.False(properties.ContainsKey("apiKey"));
        // The endpoint comes with the key from the AiConfiguration; the node has no second source.
        Assert.False(properties.ContainsKey("baseUrl"));
        Assert.False(properties.ContainsKey("mcpDelegateToCaller"));
        Assert.Contains("null", properties["temperature"]!.ToJsonString(), StringComparison.Ordinal);

        var required = node["required"]?.AsArray().Select(r => r!.GetValue<string>()).ToArray() ?? [];
        Assert.DoesNotContain("temperature", required);
        Assert.DoesNotContain("question", required);
    }

    private static IPipelineConfigurationSerializer Serializer()
    {
        var services = new ServiceCollection();
        services.AddDataPipelineSerializer().AddMeshDataPipelineNodes();
        return services.BuildServiceProvider().GetRequiredService<IPipelineConfigurationSerializer>();
    }
}
