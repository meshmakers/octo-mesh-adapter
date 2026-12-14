using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     Which model a query uses. <c>LlmQuery@1</c>: the node's <c>model</c>, then the prompt template's model, then
///     the AiConfiguration's <c>aiModel</c> as the default. <c>AnthropicAiQuery@1</c> keeps its order: template,
///     AiConfiguration, node. The options come from the nodes' own mapping, so the tests cover what the nodes run.
/// </summary>
public class LlmQueryModelPrecedenceTests
{
    private const string ApiKey = "sk-test-precedence-0123456789";

    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly IGlobalConfiguration _configuration = A.Fake<IGlobalConfiguration>();
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly List<string> _log = [];

    public LlmQueryModelPrecedenceTests()
    {
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(_configuration);
        A.CallTo(() => _configuration.IsDefined("ai")).Returns(true);
        A.CallTo(() => _configuration.GetRawJson("ai"))
            .Returns($$"""{"apiKey":"{{ApiKey}}","aiModel":"configuration-model"}""");

        A.CallTo(() => _nodeContext.Debug(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("debug: " + message));
        A.CallTo(() => _nodeContext.Info(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("info: " + message));
        A.CallTo(() => _nodeContext.Warning(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("warning: " + message));
    }

    private static AiPromptTemplateSettings Template(string? modelId) =>
        new("summary", null, "Summarise it.", null, modelId, null, null, null);

    private string ResolveLlmQuery(string? nodeModel, AiPromptTemplateSettings? template,
        string? configurationName = "ai")
    {
        var options = LlmQueryNode.ToOptions(new LlmQueryNodeConfiguration
        {
            ApiKeyConfigurationName = configurationName, Model = nodeModel
        });
        return LlmQueryEngine.ResolveModel(options, _etlContext, _nodeContext, template);
    }

    private string ResolveAnthropicAiQuery(string? nodeModel, AiPromptTemplateSettings? template) =>
        AnthropicAiQueryNode.ResolveModel(
            new AnthropicAiQueryNodeConfiguration { ApiKeyConfigurationName = "ai", Model = nodeModel },
            _etlContext, _nodeContext, template);

    private string ModelLine() => Assert.Single(_log, line => line.StartsWith("info: Using AI model", StringComparison.Ordinal));

    [Fact]
    public void LlmQuery_TheNodesModel_WinsOverTheTemplateAndTheAiConfiguration()
    {
        Assert.Equal("node-model", ResolveLlmQuery("node-model", Template("template-model")));
        Assert.Equal("info: Using AI model 'node-model' from the node", ModelLine());
    }

    [Fact]
    public void LlmQuery_WithoutANodeModel_TheTemplatesModel_WinsOverTheAiConfiguration()
    {
        Assert.Equal("template-model", ResolveLlmQuery(null, Template("template-model")));
        Assert.Equal("info: Using AI model 'template-model' from AiPromptTemplate 'summary'", ModelLine());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void LlmQuery_WithoutANodeOrTemplateModel_TheAiConfigurationsAiModelIsTheDefault(string? empty)
    {
        Assert.Equal("configuration-model", ResolveLlmQuery(empty, Template(empty)));
        Assert.Equal("info: Using AI model 'configuration-model' from AiConfiguration 'ai'", ModelLine());
    }

    [Fact]
    public void LlmQuery_WithoutAnyModel_FailsNamingTheThreeSourcesInTheirOrder()
    {
        A.CallTo(() => _configuration.GetRawJson("ai")).Returns($$"""{"apiKey":"{{ApiKey}}"}""");

        var ex = Assert.Throws<ArgumentException>(() => ResolveLlmQuery(null, Template(null)));

        Assert.StartsWith(
            "AI model is required. Set 'model' on the node, a model on the AiPromptTemplate or 'aiModel' on the " +
            "AiConfiguration", ex.Message);
        Assert.DoesNotContain(_log, line => line.StartsWith("info: Using AI model", StringComparison.Ordinal));
    }

    [Fact]
    public void LlmQuery_TheModelLine_NeverShowsTheKey()
    {
        ResolveLlmQuery(null, null);

        Assert.All(_log, line => Assert.DoesNotContain(ApiKey, line));
        Assert.Equal("info: Using AI model 'configuration-model' from AiConfiguration 'ai'", ModelLine());
    }

    [Fact]
    public void AnthropicAiQuery_KeepsItsOrder_TemplateThenAiConfigurationThenNode()
    {
        Assert.Equal("template-model", ResolveAnthropicAiQuery("node-model", Template("template-model")));
        Assert.Equal("configuration-model", ResolveAnthropicAiQuery("node-model", Template(null)));

        A.CallTo(() => _configuration.GetRawJson("ai")).Returns($$"""{"apiKey":"{{ApiKey}}"}""");
        Assert.Equal("node-model", ResolveAnthropicAiQuery("node-model", null));

        // Its log is unchanged: the model lines stay at Debug, nothing at Information.
        Assert.DoesNotContain(_log, line => line.StartsWith("info:", StringComparison.Ordinal));
        Assert.Equal(
            [
                "debug: AI model 'template-model' loaded from AiPromptTemplate 'summary'",
                "debug: AI model 'configuration-model' loaded from configuration 'ai'"
            ], _log);
    }

    [Fact]
    public void AnthropicAiQuery_WithoutAnyModel_KeepsItsMessage()
    {
        A.CallTo(() => _configuration.GetRawJson("ai")).Returns($$"""{"apiKey":"{{ApiKey}}"}""");

        var ex = Assert.Throws<ArgumentException>(() => ResolveAnthropicAiQuery(null, null));

        Assert.StartsWith(
            "AI model is required. Set 'aiModel' on the AiConfiguration (recommended) or 'model' on the node.",
            ex.Message);
    }
}
