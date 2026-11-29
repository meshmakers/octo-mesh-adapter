using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     Images and PDFs for the model (<c>attachmentPaths</c>) of <c>AnthropicAiQuery@1</c> and <c>LlmQuery@1</c>:
///     the node runs on a scripted provider that records every request body, so each test asserts the request
///     the provider would get — or that no request was made.
/// </summary>
public class LlmQueryAttachmentTests
{
    /// <summary>A 1×1 PNG.</summary>
    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    /// <summary>The start of a JFIF JPEG; the node reads the type from the bytes and never decodes the picture.</summary>
    private static readonly string JpegBase64 =
        Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9]);

    private static readonly string GifBase64 = Convert.ToBase64String("GIF89a\u0001\u0000\u0001\u0000"u8.ToArray());

    private const string Answer = """{"total":"12.40"}""";

    /// <summary>
    ///     A valid PDF of <paramref name="pages" /> pages whose only content is an inline image — the scanned
    ///     receipt without a text layer that the model has to read visually.
    /// </summary>
    internal static byte[] ImageOnlyPdf(int pages)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [" +
            string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + 2 * i} 0 R")) +
            $"] /Count {pages} >>"
        };
        const string content = "q 100 0 0 100 0 0 cm BI /W 1 /H 1 /CS /G /BPC 8 ID A EI Q";
        for (var i = 0; i < pages; i++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {4 + 2 * i} 0 R >>");
            objects.Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    private static (AnthropicAiQueryGoldenScenario Scenario, AnthropicAiQueryNodeConfiguration Config) Receipt(
        JsonObject upload, string[] attachmentPaths, bool continueOnError = false)
    {
        var data = new JsonObject
        {
            ["ocr"] = new JsonObject { ["text"] = "UNREADABLE" },
            ["upload"] = upload
        };
        var scenario = new AnthropicAiQueryGoldenScenario(data.ToJsonString());
        scenario.Configuration[AnthropicAiQueryGoldenScenario.AiConfigName] =
            ("""{"apiKey":"test-key-golden-0001","aiModel":"claude-sonnet-4-6"}""", null);
        scenario.AnthropicAnswers.Enqueue(AnthropicAiQueryGoldenScenario.AnthropicText(Answer, 900, 20));

        var config = new AnthropicAiQueryNodeConfiguration
        {
            ApiKeyConfigurationName = AnthropicAiQueryGoldenScenario.AiConfigName,
            Question = "Read the receipt total.",
            Path = "$.ocr.text",
            AttachmentPaths = attachmentPaths,
            ResponseFormat = "json",
            ContinueOnError = continueOnError,
            TargetPath = "$.ai"
        };
        return (scenario, config);
    }

    private static JsonArray UserContent(AnthropicAiQueryGoldenScenario scenario)
    {
        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        return body["messages"]!.AsArray().Last()!["content"]!.AsArray();
    }

    private static void AssertMediaBlock(JsonNode? block, string type, string mediaType, string base64)
    {
        Assert.Equal(type, block!["type"]!.GetValue<string>());
        Assert.Equal("base64", block["source"]!["type"]!.GetValue<string>());
        Assert.Equal(mediaType, block["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(base64, block["source"]!["data"]!.GetValue<string>());
    }

    private static async Task<string> AssertFailsWithoutCall(AnthropicAiQueryGoldenScenario scenario,
        Func<Task> run)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(run);
        Assert.Empty(scenario.ProviderBodies);
        return error.Message;
    }

    [Fact]
    public async Task Png_IsSentAsImageBlockBeforeThePrompt_AndTheAnswerIsWritten()
    {
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"]);

        await scenario.RunAsync(config);

        var content = UserContent(scenario);
        Assert.Equal(2, content.Count);
        AssertMediaBlock(content[0], "image", "image/png", PngBase64);
        Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
        Assert.Contains("Read the receipt total.", content[1]!["text"]!.GetValue<string>());
        Assert.Contains("UNREADABLE", content[1]!["text"]!.GetValue<string>());
        Assert.Equal("12.40", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Fact]
    public async Task Jpeg_AsDataUrl_IsSentWithTheTypeOfItsBytes()
    {
        // The data URL claims PNG; the bytes are a JPEG, and the bytes decide.
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = "data:image/png;base64," + JpegBase64 },
            ["$.upload.photo"]);

        await scenario.RunAsync(config);

        AssertMediaBlock(UserContent(scenario)[0], "image", "image/jpeg", JpegBase64);
    }

    [Fact]
    public async Task ImageOnlyPdf_IsSentAsNativeDocumentBlock()
    {
        var pdf = Convert.ToBase64String(ImageOnlyPdf(2));
        var (scenario, config) = Receipt(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);

        await scenario.RunAsync(config);

        var content = UserContent(scenario);
        AssertMediaBlock(content[0], "document", "application/pdf", pdf);
        Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task MixedAttachments_KeepTheirOrder_AndTheCachedSourceCarriesTheBreakpoint()
    {
        var pdf = Convert.ToBase64String(ImageOnlyPdf(1));
        var (scenario, config) = Receipt(
            new JsonObject { ["pages"] = new JsonArray(PngBase64, JpegBase64), ["scan"] = pdf },
            ["$.upload.pages", "$.missing", "$.upload.scan"]);

        await scenario.RunAsync(config with { CacheSource = true });

        var content = UserContent(scenario);
        Assert.Equal(5, content.Count);
        AssertMediaBlock(content[0], "image", "image/png", PngBase64);
        AssertMediaBlock(content[1], "image", "image/jpeg", JpegBase64);
        AssertMediaBlock(content[2], "document", "application/pdf", pdf);
        Assert.Equal("ephemeral", content[3]!["cache_control"]!["type"]!.GetValue<string>());
        Assert.Null(content[4]!["cache_control"]);
    }

    [Fact]
    public async Task AttachmentsWithoutMainContent_StillQueryTheModel()
    {
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"]);

        await scenario.RunAsync(config with { Path = "$.nothing" });

        AssertMediaBlock(UserContent(scenario)[0], "image", "image/png", PngBase64);
    }

    [Theory]
    [InlineData("gif", "image/gif")]
    [InlineData("text", "text/plain")]
    public async Task UnsupportedType_FailsNamingPathAndType_AndSendsNothing(string kind, string detected)
    {
        var value = kind == "gif" ? GifBase64 : Convert.ToBase64String("just a note"u8.ToArray());
        var (scenario, config) = Receipt(new JsonObject { ["file"] = value }, ["$.upload.file"]);

        var message = await AssertFailsWithoutCall(scenario, () => scenario.RunAsync(config));

        Assert.Contains("'$.upload.file'", message);
        Assert.Contains(detected, message);
    }

    [Fact]
    public async Task NotBase64_FailsNamingThePath()
    {
        var (scenario, config) = Receipt(new JsonObject { ["file"] = "not base64 at all!" }, ["$.upload.file"]);

        var message = await AssertFailsWithoutCall(scenario, () => scenario.RunAsync(config));

        Assert.Contains("'$.upload.file' is not valid base64", message);
    }

    [Fact]
    public async Task ItemAboveTheByteLimit_FailsBeforeTheCall()
    {
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"]);
        var size = Convert.FromBase64String(PngBase64).Length;

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachmentBytes = size - 1 }));

        Assert.Contains("'$.upload.photo'", message);
        Assert.Contains($"{size} bytes", message);
        Assert.Contains($"maxAttachmentBytes = {size - 1}", message);
    }

    [Fact]
    public async Task ItemAboveTheByteLimit_IsRefusedFromItsBase64Length_BeforeItIsDecoded()
    {
        // Not base64 at all: decoding would fail with another message, so the limit error proves no decode ran.
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = new string('!', 4000) }, ["$.upload.photo"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachmentBytes = 1000 }));

        Assert.Contains("'$.upload.photo': 3000 bytes exceed the limit maxAttachmentBytes = 1000", message);
    }

    [Fact]
    public void DecodedLength_IsExact_AndIgnoresWhiteSpace()
    {
        Assert.Equal(Convert.FromBase64String(PngBase64).Length, LlmAttachmentLoader.DecodedLength(PngBase64));
        Assert.Equal(1, LlmAttachmentLoader.DecodedLength("QQ=="));
        Assert.Equal(2, LlmAttachmentLoader.DecodedLength("QUI=\n"));
        Assert.Equal(3, LlmAttachmentLoader.DecodedLength("QU\r\nJD"));
    }

    [Fact]
    public void DefaultByteLimit_IsTheMessagesApiImageLimit_AsBase64()
    {
        // The Messages API refuses an image whose base64 text is over 5 MiB.
        var base64Length = 4L * ((LlmAttachmentDefaults.MaxAttachmentBytes + 2) / 3);
        Assert.True(base64Length <= 5 * 1024 * 1024, $"{base64Length}");
        Assert.True(4L * ((LlmAttachmentDefaults.MaxAttachmentBytes + 3) / 3) > 5 * 1024 * 1024);
    }

    [Fact]
    public async Task PdfPagesOfAllPdfs_CountTogether()
    {
        var pdf = Convert.ToBase64String(ImageOnlyPdf(2));
        var (scenario, config) = Receipt(new JsonObject { ["scans"] = new JsonArray(pdf, pdf) }, ["$.upload.scans"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxPdfPages = 3 }));

        Assert.Contains("'$.upload.scans[1]': the PDFs reach 4 pages", message);
        Assert.Contains("maxPdfPages = 3", message);
    }

    [Fact]
    public async Task MoreItemsThanTheCountLimit_FailBeforeTheCall()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["pages"] = new JsonArray(PngBase64, PngBase64, PngBase64) }, ["$.upload.pages"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachments = 2 }));

        Assert.Contains("'$.upload.pages'", message);
        Assert.Contains("3 items", message);
        Assert.Contains("maxAttachments = 2", message);
    }

    [Fact]
    public async Task TotalAboveTheTotalLimit_FailsBeforeTheCall()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["pages"] = new JsonArray(PngBase64, PngBase64) }, ["$.upload.pages"]);
        var size = Convert.FromBase64String(PngBase64).Length;

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxTotalAttachmentBytes = size + 1 }));

        Assert.Contains("'$.upload.pages[1]'", message);
        Assert.Contains($"{2 * size} bytes", message);
        Assert.Contains($"maxTotalAttachmentBytes = {size + 1}", message);
    }

    [Fact]
    public async Task PdfAboveThePageLimit_FailsBeforeTheCall()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["scan"] = Convert.ToBase64String(ImageOnlyPdf(3)) }, ["$.upload.scan"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxPdfPages = 2 }));

        Assert.Contains("'$.upload.scan'", message);
        Assert.Contains("3 pages", message);
        Assert.Contains("maxPdfPages = 2", message);
    }

    [Fact]
    public async Task LimitError_WithContinueOnError_IsLoggedAndThePipelineGoesOn()
    {
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"],
            continueOnError: true);

        await scenario.RunAsync(config with { MaxAttachmentBytes = 1 });

        Assert.Empty(scenario.ProviderBodies);
        Assert.Null(JsonNode.Parse(scenario.FinalData!)!["ai"]);
    }

    [Fact]
    public async Task LlmQueryWithAnthropic_SendsTheSameRequestAsAnthropicAiQuery()
    {
        var pdf = Convert.ToBase64String(ImageOnlyPdf(1));
        var upload = new JsonObject { ["photo"] = PngBase64, ["scan"] = pdf };
        var (direct, config) = Receipt(upload.DeepClone().AsObject(), ["$.upload.photo", "$.upload.scan"]);
        var (viaLlmQuery, _) = Receipt(upload.DeepClone().AsObject(), ["$.upload.photo", "$.upload.scan"]);

        await direct.RunAsync(config);
        await viaLlmQuery.RunLlmQueryAsync(config);

        Assert.Equal(Assert.Single(direct.ProviderBodies), Assert.Single(viaLlmQuery.ProviderBodies));
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_SendsTheImageAsImagePart()
    {
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"]);
        scenario.UseOpenAiCompatibleEndpoint(AnthropicAiQueryGoldenScenario.OpenAiText(Answer, 900, 20));

        await scenario.RunLlmQueryAsync(config, LlmProvider.OpenAiCompatible);

        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        var content = body["messages"]!.AsArray().Last()!["content"]!.AsArray();
        Assert.Equal(2, content.Count);
        Assert.Equal("image_url", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("data:image/png;base64," + PngBase64, content[0]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
        Assert.Contains("Read the receipt total.", content[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_FailsOnAPdf_AndSendsNothing()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["scan"] = Convert.ToBase64String(ImageOnlyPdf(1)) }, ["$.upload.scan"]);
        scenario.UseOpenAiCompatibleEndpoint(AnthropicAiQueryGoldenScenario.OpenAiText(Answer, 900, 20));

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunLlmQueryAsync(config, LlmProvider.OpenAiCompatible));

        Assert.Contains("'$.upload.scan' is a PDF", message);
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDB }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 }, "image/png")]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "application/pdf")]
    [InlineData(new byte[] { 0x0A, 0x0A, 0x25, 0x50, 0x44, 0x46, 0x2D }, "application/pdf")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "image/gif")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, "image/webp")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, "application/zip")]
    [InlineData(new byte[] { 0x00, 0x01, 0x02 }, "unknown binary content")]
    public void DetectMediaType_ReadsTheBytes(byte[] bytes, string expected)
    {
        Assert.Equal(expected, LlmAttachmentLoader.DetectMediaType(bytes));
    }

    [Fact]
    public void Load_LogsPathTypeAndSize_NeverTheContent()
    {
        var dataContext = A.Fake<IDataContext>();
        A.CallTo(() => dataContext.GetKind("$.photo")).Returns(DataKind.String);
        A.CallTo(() => dataContext.Get<string>("$.photo")).Returns(PngBase64);
        var nodeContext = A.Fake<INodeContext>();
        var options = new LlmQueryOptions
        {
            NodeDisplayName = "AnthropicAiQuery@1", McpClientName = "test", DefaultSystemPrompt = "",
            AttachmentPaths = ["$.photo"]
        };

        var attachments = LlmAttachmentLoader.Load(options, dataContext, nodeContext);

        Assert.Single(attachments);
        var logged = Fake.GetCalls(nodeContext).SelectMany(call => call.Arguments).OfType<string>().ToList();
        Assert.Contains(logged, line => line.Contains("'$.photo': image/png, 70 bytes", StringComparison.Ordinal));
        Assert.DoesNotContain(logged, line => line.Contains(PngBase64[..16], StringComparison.Ordinal));
    }
}
