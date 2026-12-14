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

    /// <summary>
    ///     A 64x48 JPEG: within <c>maxImageDimension</c>, so it is sent byte for byte (the node reads its header for
    ///     the dimensions, so it has to be a real picture).
    /// </summary>
    private static readonly string JpegBase64 = Convert.ToBase64String(TestImages.Jpeg(64, 48));

    private static readonly string GifBase64 = Convert.ToBase64String("GIF89a\u0001\u0000\u0001\u0000"u8.ToArray());

    private const string Answer = """{"total":"12.40"}""";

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
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(2));
        var (scenario, config) = Receipt(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);

        await scenario.RunAsync(config);

        var content = UserContent(scenario);
        AssertMediaBlock(content[0], "document", "application/pdf", pdf);
        Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task MixedAttachments_KeepTheirOrder_AndTheCachedSourceCarriesTheBreakpoint()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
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
        // Without downscaling the per-item limit bounds the input (with it, the bytes sent).
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = new string('!', 4000) }, ["$.upload.photo"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachmentBytes = 1000, MaxImageDimension = 0 }));

        Assert.Contains("'$.upload.photo': 3000 bytes exceed the limit maxAttachmentBytes = 1000", message);
    }

    [Fact]
    public async Task WithDownscaling_TheTotalLimitBoundsAnItemBeforeItIsDecoded()
    {
        // The per-item limit applies to the downscaled bytes, so before decoding only the total bounds
        // an item; not base64 at all, so the limit error proves no decode ran.
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = new string('!', 4000) }, ["$.upload.photo"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachmentBytes = 1000, MaxTotalAttachmentBytes = 2000 }));

        Assert.Contains("'$.upload.photo': 3000 bytes exceed the limit maxTotalAttachmentBytes = 2000", message);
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
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(2));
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
            new JsonObject { ["scan"] = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(3)) }, ["$.upload.scan"]);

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
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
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
            new JsonObject { ["scan"] = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1)) }, ["$.upload.scan"]);
        scenario.UseOpenAiCompatibleEndpoint(AnthropicAiQueryGoldenScenario.OpenAiText(Answer, 900, 20));

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunLlmQueryAsync(config, LlmProvider.OpenAiCompatible));

        Assert.Contains("'$.upload.scan' is a PDF", message);
        Assert.Contains("allowPdfAttachments: true", message);
    }

    /// <summary>
    ///     <c>LlmQuery@1</c> on an OpenAI-compatible endpoint with <c>allowPdfAttachments: true</c>, on the attachments
    ///     of <paramref name="upload" />. Without the option see
    ///     <see cref="LlmQueryWithOpenAiCompatible_FailsOnAPdf_AndSendsNothing" />.
    /// </summary>
    private static (AnthropicAiQueryGoldenScenario Scenario, LlmQueryNodeConfiguration Config) OpenAiWithPdfs(
        JsonObject upload, string[] attachmentPaths)
    {
        var (scenario, config) = Receipt(upload, attachmentPaths);
        scenario.UseOpenAiCompatibleEndpoint(AnthropicAiQueryGoldenScenario.OpenAiText(Answer, 900, 20));
        return (scenario, AnthropicAiQueryGoldenScenario.ToLlmQuery(config) with
        {
            Provider = LlmProvider.OpenAiCompatible,
            AllowPdfAttachments = true
        });
    }

    private static JsonArray OpenAiUserContent(AnthropicAiQueryGoldenScenario scenario)
    {
        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        return body["messages"]!.AsArray().Last()!["content"]!.AsArray();
    }

    private static void AssertFilePart(JsonNode? part, string filename, string base64)
    {
        Assert.Equal("file", part!["type"]!.GetValue<string>());
        Assert.Equal(filename, part["file"]!["filename"]!.GetValue<string>());
        Assert.Equal("data:application/pdf;base64," + base64, part["file"]!["file_data"]!.GetValue<string>());
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_AndAllowPdfAttachments_SendsThePdfAsFilePart()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);

        await scenario.RunLlmQueryAsync(config);

        var content = OpenAiUserContent(scenario);
        Assert.Equal(2, content.Count);
        AssertFilePart(content[0], "upload_scan.pdf", pdf);
        Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
        Assert.Contains("Read the receipt total.", content[1]!["text"]!.GetValue<string>());
        Assert.Equal("12.40", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_AndAllowPdfAttachments_KeepsImagesAndPdfsInOrder()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(
            new JsonObject { ["pages"] = new JsonArray(PngBase64, pdf, JpegBase64, pdf) }, ["$.upload.pages"]);

        await scenario.RunLlmQueryAsync(config);

        var content = OpenAiUserContent(scenario);
        Assert.Equal(5, content.Count);
        Assert.Equal("data:image/png;base64," + PngBase64, content[0]!["image_url"]!["url"]!.GetValue<string>());
        AssertFilePart(content[1], "upload_pages_1.pdf", pdf);
        Assert.Equal("data:image/jpeg;base64," + JpegBase64, content[2]!["image_url"]!["url"]!.GetValue<string>());
        AssertFilePart(content[3], "upload_pages_3.pdf", pdf);
        Assert.Equal("text", content[4]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_AndAllowPdfAttachments_KeepsThePageLimit()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(3));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunLlmQueryAsync(config with { MaxPdfPages = 2 }));

        Assert.Contains("'$.upload.scan'", message);
        Assert.Contains("3 pages", message);
        Assert.Contains("maxPdfPages = 2", message);
    }

    /// <summary>An HTTP 400 of the endpoint with the given error message, as OpenAI answers it.</summary>
    private static Func<HttpResponseMessage> BadRequest(string errorMessage) => () =>
        new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["message"] = errorMessage,
                        ["type"] = "invalid_request_error",
                        ["param"] = null,
                        ["code"] = null
                    }
                }.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
        };

    private const string EchoMarker = "ECHOED-REQUEST-CONTENT-7f3a";

    /// <summary>
    ///     An HTTP 400 of the endpoint whose request schema check refuses the type of a content part; the message
    ///     names only the JSON path and the allowed values, not the file, the PDF or a content type.
    /// </summary>
    private static Func<HttpResponseMessage> SchemaBadRequest() => BadRequest(
        "'messages.0' : the following must hold [('messages.0.content.0.type' : value must be one of " +
        $"['text', 'image_url', 'document'])] {EchoMarker}");

    [Theory]
    [InlineData("Invalid content type. file is not supported by this model.")]
    [InlineData("Unknown part type: file")]
    [InlineData("This model does not support PDF input.")]
    [InlineData("The model gpt-unknown does not exist.")]
    public async Task LlmQueryWithOpenAiCompatible_ABadRequestToARequestWithAPdf_FailsSayingSo_WithoutTheBody(
        string refusal)
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);
        scenario.ProviderFailure = BadRequest($"{refusal} {EchoMarker}");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunLlmQueryAsync(config));

        Assert.Single(scenario.ProviderBodies);
        AssertPdfRefusal(error.Message);
        Assert.DoesNotContain(refusal, error.Message);
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_ASchemaCheckThatRefusesTheFilePartType_FailsSayingSo()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);
        scenario.ProviderFailure = SchemaBadRequest();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunLlmQueryAsync(config));

        Assert.Single(scenario.ProviderBodies);
        AssertPdfRefusal(error.Message);
        Assert.DoesNotContain("image_url", error.Message);
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_AnErrorArrayRefusingThePdf_FailsSayingSo()
    {
        // Some endpoints answer every error as an array of one error object.
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);
        scenario.ProviderFailure = () => new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                new JsonArray
                {
                    new JsonObject
                    {
                        ["error"] = new JsonObject
                        {
                            ["code"] = 400,
                            ["message"] = $"Request contains an invalid argument. {EchoMarker}",
                            ["status"] = "INVALID_ARGUMENT"
                        }
                    }
                }.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
        };

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunLlmQueryAsync(config));

        Assert.Single(scenario.ProviderBodies);
        AssertPdfRefusal(error.Message);
        Assert.DoesNotContain("gateway/ingress", error.Message);
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_AContextWindowBadRequestWithAPdf_KeepsItsOwnMessage()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);
        scenario.ProviderFailure = BadRequest(
            "This model's maximum context length is 8192 tokens. However, your messages resulted in 9000 tokens.");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunLlmQueryAsync(config));

        Assert.DoesNotContain("PDF", error.Message);
        Assert.Contains("exceeds the model's context window", error.Message);
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_ATemperatureRefusalWithAPdf_IsNoPdfRefusal_AndAsksAgainWithoutIt()
    {
        // A refused temperature is classified before the PDF: the node asks once more without the temperature,
        // still with the PDF, instead of failing as if the endpoint refused the file.
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["scan"] = pdf }, ["$.upload.scan"]);
        var refusal = BadRequest(
            $"Unsupported value: 'temperature' does not support 0.2 with this model. {EchoMarker}");
        scenario.ProviderFailure = () =>
        {
            scenario.ProviderFailure = null;
            return refusal();
        };

        await scenario.RunLlmQueryAsync(config with { Temperature = 0.2 });

        Assert.Equal(2, scenario.ProviderBodies.Count);
        var refused = JsonNode.Parse(scenario.ProviderBodies[0])!;
        var repeated = JsonNode.Parse(scenario.ProviderBodies[1])!;
        Assert.Equal(0.2, refused["temperature"]!.GetValue<double>());
        Assert.Null(repeated["temperature"]);
        AssertFilePart(repeated["messages"]!.AsArray().Last()!["content"]!.AsArray()[0], "upload_scan.pdf", pdf);
        Assert.Equal("12.40", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Invalid content type: file.")]
    [InlineData(null)]
    public async Task LlmQueryWithOpenAiCompatible_ABadRequestWithoutAPdf_KeepsTheProviderAnswer(string? refusal)
    {
        var (scenario, config) = OpenAiWithPdfs(new JsonObject { ["photo"] = PngBase64 }, ["$.upload.photo"]);
        scenario.ProviderFailure = refusal == null ? SchemaBadRequest() : BadRequest(refusal);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunLlmQueryAsync(config));

        Assert.DoesNotContain("PDF", error.Message);
        Assert.Contains("Provider API error (HTTP 400 BadRequest).", error.Message);
        Assert.Contains(refusal ?? "value must be one of", error.Message);
    }

    private static void AssertPdfRefusal(string message)
    {
        Assert.Contains("refused the request with a PDF attachment (HTTP 400)", message);
        Assert.Contains("probably does not accept PDF files", message);
        Assert.Contains("llm.example.test", message);
        Assert.Contains("Remove the PDF or use an endpoint and model that read PDF files.", message);
        Assert.Contains("The endpoint's answer is not shown.", message);
        Assert.DoesNotContain(EchoMarker, message);
    }

    [Fact]
    public async Task LlmQueryWithAnthropic_IgnoresAllowPdfAttachments()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var upload = new JsonObject { ["photo"] = PngBase64, ["scan"] = pdf };
        var (withOption, config) = Receipt(upload.DeepClone().AsObject(), ["$.upload.photo", "$.upload.scan"]);
        var (withoutOption, _) = Receipt(upload.DeepClone().AsObject(), ["$.upload.photo", "$.upload.scan"]);
        var llmQuery = AnthropicAiQueryGoldenScenario.ToLlmQuery(config) with { Provider = LlmProvider.Anthropic };

        await withOption.RunLlmQueryAsync(llmQuery with { AllowPdfAttachments = true });
        await withoutOption.RunLlmQueryAsync(llmQuery);

        Assert.Equal(Assert.Single(withoutOption.ProviderBodies), Assert.Single(withOption.ProviderBodies));
    }

    [Theory]
    [InlineData("$.upload.scan", "upload_scan.pdf")]
    [InlineData("$.upload.scans[1]", "upload_scans_1.pdf")]
    [InlineData("$['invoice file'].data", "invoice_file_data.pdf")]
    [InlineData("$", "document.pdf")]
    public void PdfFileName_IsTheDataPath(string path, string expected)
    {
        Assert.Equal(expected, LlmAttachmentLoader.PdfFileName(path));
    }

    [Fact]
    public void PdfFileName_IsAtMost64CharactersAndTheExtension()
    {
        var name = LlmAttachmentLoader.PdfFileName("$." + new string('a', 100));

        Assert.Equal(new string('a', 64) + ".pdf", name);
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDB }, "image/jpeg")]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 }, "image/png")]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "application/pdf")]
    [InlineData(new byte[] { 0x0A, 0x0A, 0x25, 0x50, 0x44, 0x46, 0x2D }, "application/pdf")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "image/gif")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 }, "image/webp")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, "application/zip")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x25, 0x50, 0x44, 0x46, 0x2D }, "application/zip")]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x25, 0x50, 0x44, 0x46, 0x2D }, "image/gif")]
    [InlineData(new byte[] { 0x42, 0x4D, 0x57, 0x20, 0x69, 0x6E, 0x76, 0x6F, 0x69, 0x63, 0x65 }, "text/plain")]
    [InlineData(new byte[] { 0x42, 0x4D, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 40, 0, 0, 0 }, "image/bmp")]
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
        Assert.Contains(logged,
            line => line.Contains("'$.photo': image/png, 70 bytes, 1x1 px", StringComparison.Ordinal));
        Assert.DoesNotContain(logged, line => line.Contains(PngBase64[..16], StringComparison.Ordinal));
    }
}
