using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     <c>AnthropicAiQuery@1</c> is deprecated in favour of <c>LlmQuery@1</c> the same way as <c>ApplyChanges@1</c>:
///     through <see cref="NodeDeprecatedAttribute" />. The SDK turns the attribute into the schema extensions
///     <c>x-deprecated</c> / <c>x-deprecationMessage</c> (read by the pipeline editor) and into the warning
///     "Pipeline uses deprecated node {NodeQualifiedName}. … {DeprecationMessage}", logged once per deprecated node type
///     when a pipeline is registered and once per execution (<see cref="NodeDeprecationInspector" />). The node itself
///     keeps running unchanged.
/// </summary>
[Collection(PipelineSchemaCollection.Name)]
public class AnthropicAiQueryDeprecationTests(PipelineSchemaFixture schema)
{
    [Fact]
    public void Schema_FlagsAnthropicAiQueryAsDeprecated_AndNamesLlmQueryAsReplacement()
    {
        var node = schema.NodeSchema("AnthropicAiQuery@1");

        Assert.True(node["x-deprecated"]?.GetValue<bool>());
        Assert.Contains("LlmQuery@1", node["x-deprecationMessage"]?.GetValue<string>());
    }

    [Fact]
    public void Schema_FlagsAnthropicAiQueryLikeApplyChangesVersion1()
    {
        var applyChanges = schema.NodeSchema("ApplyChanges@1");
        var anthropic = schema.NodeSchema("AnthropicAiQuery@1");

        Assert.True(applyChanges["x-deprecated"]?.GetValue<bool>());
        Assert.Equal(applyChanges["x-deprecated"]?.GetValue<bool>(), anthropic["x-deprecated"]?.GetValue<bool>());
        Assert.Equal(applyChanges["x-deprecationMessage"] is not null, anthropic["x-deprecationMessage"] is not null);
    }

    [Fact]
    public void DeprecationMessage_DoesNotPromiseIdenticalOptions()
    {
        var message = schema.NodeSchema("AnthropicAiQuery@1")["x-deprecationMessage"]!.GetValue<string>();

        Assert.Equal("Use LlmQuery@1 instead; see the migration notes in the node documentation.", message);
    }

    [Fact]
    public void Schema_DoesNotFlagTheReplacement()
    {
        var node = schema.NodeSchema("LlmQuery@1");

        Assert.Null(node["x-deprecated"]);
        Assert.Null(node["x-deprecationMessage"]);
    }

    [Fact]
    public void Schema_KeepsTheOptionsOfAnthropicAiQuery()
    {
        var properties = schema.NodeSchema("AnthropicAiQuery@1")["properties"]!.AsObject()
            .Select(p => p.Key).ToHashSet();

        foreach (var option in new[]
                 {
                     "apiKeyConfigurationName", "model", "question", "path", "targetPath", "jsonSchema",
                     "mcpServiceAccountConfigName", "usageOutputPath"
                 })
        {
            Assert.Contains(option, properties);
        }
    }

    [Fact]
    public void Inspector_ReportsAnthropicAiQueryOnce_WithTheReplacementInTheMessage()
    {
        var root = new NodeDefinitionRoot
        {
            Transformations =
            [
                new AnthropicAiQueryNodeConfiguration(),
                new GroupNodeConfiguration { Transformations = [new AnthropicAiQueryNodeConfiguration()] },
                new LlmQueryNodeConfiguration()
            ]
        };

        var usage = Assert.Single(NodeDeprecationInspector.FindDeprecatedNodes(root));

        Assert.Equal("AnthropicAiQuery@1", usage.QualifiedName);
        Assert.Contains("LlmQuery@1", usage.Message);
    }

    [Fact]
    public void Inspector_ReportsAnthropicAiQueryNextToApplyChangesVersion1()
    {
        var root = new NodeDefinitionRoot
        {
            Transformations = [new ApplyChangesNodeConfiguration(), new AnthropicAiQueryNodeConfiguration()]
        };

        var names = NodeDeprecationInspector.FindDeprecatedNodes(root).Select(u => u.QualifiedName).ToHashSet();

        Assert.Equal(new HashSet<string> { "ApplyChanges@1", "AnthropicAiQuery@1" }, names);
    }

    [Fact]
    public void Inspector_ReportsNothingForAPipelineOnLlmQuery()
    {
        var root = new NodeDefinitionRoot { Transformations = [new LlmQueryNodeConfiguration()] };

        Assert.Empty(NodeDeprecationInspector.FindDeprecatedNodes(root));
    }
}
