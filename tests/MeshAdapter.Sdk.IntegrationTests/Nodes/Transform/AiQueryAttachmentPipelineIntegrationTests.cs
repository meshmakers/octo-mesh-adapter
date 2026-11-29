using System.Text.Json;
using System.Text.Json.Nodes;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using MeshAdapter.Sdk.Tests.Nodes.Transform;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Transform;

/// <summary>
///     Images and PDFs (<c>attachmentPaths</c>) in a pipeline: the YAML is read by the adapter's serializer, run by
///     the real orchestrator, and the node is built by the adapter's own container with its provider HTTP client.
///     The scripted provider records every request body.
/// </summary>
[Collection("Sequential")]
public class AiQueryAttachmentPipelineIntegrationTests(AiQueryPipelineFixture fixture)
    : IClassFixture<AiQueryPipelineFixture>
{
    private static readonly OctoObjectId PipelineId = new("000000000000000000009310");

    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private static AnthropicAiQueryGoldenScenario Receipt(JsonObject upload)
    {
        var data = new JsonObject { ["ocr"] = new JsonObject { ["text"] = "UNREADABLE" }, ["upload"] = upload };
        var scenario = new AnthropicAiQueryGoldenScenario(data.ToJsonString());
        scenario.Configuration[AnthropicAiQueryGoldenScenario.AiConfigName] =
            ("""{"apiKey":"test-key-golden-0001","aiModel":"claude-sonnet-4-6"}""", null);
        scenario.AnthropicAnswers.Enqueue(
            AnthropicAiQueryGoldenScenario.AnthropicText("""{"total":"12.40"}""", 900, 20));
        return scenario;
    }

    private static string Pipeline(string type, string extra = "") => $"""
        transformations:
          - type: {type}
            apiKeyConfigurationName: AnthropicAiConfig
            question: "Read the receipt total."
            path: $.ocr.text
            attachmentPaths:
              - $.upload.photo
              - $.upload.scan
            responseFormat: json
            targetPath: $.ai
        {extra}
        """;

    [Theory]
    [InlineData("AnthropicAiQuery@1")]
    [InlineData("LlmQuery@1")]
    public async Task PhotoAndScannedPdf_AreSentAsImageAndDocumentBlocks_AndTheAnswerIsWritten(string type)
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var scenario = Receipt(new JsonObject { ["photo"] = PngBase64, ["scan"] = pdf });

        await RunAsync(scenario, Pipeline(type));

        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        var content = body["messages"]!.AsArray().Last()!["content"]!.AsArray();
        Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("image/png", content[0]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(PngBase64, content[0]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("document", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("application/pdf", content[1]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(pdf, content[1]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("text", content[2]!["type"]!.GetValue<string>());
        Assert.Equal("12.40", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("AnthropicAiQuery@1")]
    [InlineData("LlmQuery@1")]
    public async Task AReceiptPhoto_IsDownscaledWithTheImageOptionsFromTheYaml(string type)
    {
        // maxImageDimension and imageJpegQuality are read from the YAML; the 3072x4096 photo goes out as
        // a 750x1000 JPEG, the PDF next to it unchanged.
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var scenario = Receipt(new JsonObject
        {
            ["photo"] = Convert.ToBase64String(TestImages.ReceiptPhoto()), ["scan"] = pdf
        });

        await RunAsync(scenario, Pipeline(type, """
                maxImageDimension: 1000
                imageJpegQuality: 70
            """));

        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        var content = body["messages"]!.AsArray().Last()!["content"]!.AsArray();
        Assert.Equal("image/jpeg", content[0]!["source"]!["media_type"]!.GetValue<string>());
        using (var sent = TestImages.Decode(content[0]!["source"]!["data"]!.GetValue<string>()))
        {
            Assert.Equal(750, sent.Width);
            Assert.Equal(1000, sent.Height);
        }

        Assert.Equal(pdf, content[1]!["source"]!["data"]!.GetValue<string>());
        Assert.Equal("12.40", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnUnsupportedType_FailsTheNode_AndNothingIsSent()
    {
        var gif = Convert.ToBase64String("GIF89a\u0001\u0000\u0001\u0000"u8.ToArray());
        var scenario = Receipt(new JsonObject { ["photo"] = gif });

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(scenario, Pipeline("AnthropicAiQuery@1")));

        Assert.Contains("'$.upload.photo' is image/gif", ex.ToString(), StringComparison.Ordinal);
        Assert.Empty(scenario.ProviderBodies);
    }

    [Fact]
    public async Task ALimitFromTheYaml_WithContinueOnError_StopsTheCall_AndThePipelineGoesOn()
    {
        var scenario = Receipt(new JsonObject { ["photo"] = PngBase64 });

        await RunAsync(scenario, Pipeline("LlmQuery@1", """
                maxAttachmentBytes: 10
                continueOnError: true
            """));

        Assert.Empty(scenario.ProviderBodies);
        Assert.Null(JsonNode.Parse(scenario.FinalData!)!["ai"]);
    }

    private async Task RunAsync(AnthropicAiQueryGoldenScenario scenario, string yaml)
    {
        fixture.EnsureInitialized();
        fixture.Http.SwitchTo(scenario.CreateWire());

        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        IMeshEtlContext etlContext = new MeshEtlContext(AnthropicAiQueryGoldenScenario.Tenant, repository, PipelineId,
            Guid.NewGuid(), new RtEntityId("System/RtDataPipeline", PipelineId), DateTime.UtcNow, null,
            scenario.CreateGlobalConfiguration(), new Dictionary<string, object?>());

        var definition = await fixture.GetService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);
        var result = await fixture.GetService<IEtlDataOrchestrator>()
            .ExecutePipelineAsync(definition, etlContext, value: JsonNode.Parse(scenario.DataJson)!.AsObject());

        scenario.SetFinalData((result as JsonNode ?? JsonSerializer.SerializeToNode(result))?.ToJsonString());
    }
}
