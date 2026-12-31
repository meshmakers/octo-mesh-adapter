using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using SkiaSharp;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     Large image attachments are downscaled to <c>maxImageDimension</c> before the call, and a refusal
///     by a gateway or ingress in between is reported as such. The node runs on a scripted provider that records
///     every request body; no real API is called.
/// </summary>
public class LlmQueryImageDownscaleTests
{
    private const string Answer = """{"total":"23.47"}""";

    private static (AnthropicAiQueryGoldenScenario Scenario, AnthropicAiQueryNodeConfiguration Config) Receipt(
        JsonObject upload, params string[] attachmentPaths)
    {
        var data = new JsonObject { ["upload"] = upload };
        var scenario = new AnthropicAiQueryGoldenScenario(data.ToJsonString());
        scenario.Configuration[AnthropicAiQueryGoldenScenario.AiConfigName] =
            ("""{"apiKey":"test-key-golden-0001","aiModel":"claude-sonnet-4-6"}""", null);
        scenario.AnthropicAnswers.Enqueue(AnthropicAiQueryGoldenScenario.AnthropicText(Answer, 900, 20));

        var config = new AnthropicAiQueryNodeConfiguration
        {
            ApiKeyConfigurationName = AnthropicAiQueryGoldenScenario.AiConfigName,
            Question = "Read the receipt total and date.",
            Path = "$.upload.text",
            AttachmentPaths = attachmentPaths,
            ResponseFormat = "json",
            TargetPath = "$.ai"
        };
        return (scenario, config);
    }

    private static JsonArray UserContent(AnthropicAiQueryGoldenScenario scenario)
    {
        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        return body["messages"]!.AsArray().Last()!["content"]!.AsArray();
    }

    private static (string MediaType, string Data) ImageBlock(JsonNode? block)
    {
        Assert.Equal("image", block!["type"]!.GetValue<string>());
        return (block["source"]!["media_type"]!.GetValue<string>(), block["source"]!["data"]!.GetValue<string>());
    }

    private static async Task<string> AssertFailsWithoutCall(AnthropicAiQueryGoldenScenario scenario,
        Func<Task> run)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(run);
        Assert.Empty(scenario.ProviderBodies);
        return error.Message;
    }

    [Fact]
    public async Task ReceiptPhoto3072x4096_IsSentAs1176x1568Jpeg_AndTheRequestStaysBelow768KB()
    {
        // The 4.45 MiB photo is above the 3.75 MiB per-item limit as it comes, and passes because the
        // limit applies to what is sent.
        var photo = TestImages.ReceiptPhoto();
        Assert.True(photo.Length > LlmAttachmentDefaults.MaxAttachmentBytes);
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(photo) },
            "$.upload.photo");

        await scenario.RunAsync(config);

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal("image/jpeg", mediaType);
        using (var sent = TestImages.Decode(data))
        {
            Assert.Equal(1176, sent.Width);
            Assert.Equal(1568, sent.Height);
        }

        var body = Assert.Single(scenario.ProviderBodies);
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        Assert.True(data.Length <= 600 * 1024, $"base64 of the image is {data.Length} characters");
        Assert.True(bodyBytes < 768 * 1024, $"the request body is {bodyBytes} bytes");
        Assert.Equal("23.47", JsonNode.Parse(scenario.FinalData!)!["ai"]!["total"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(2, false, "right", "top")]
    [InlineData(3, false, "right", "bottom")]
    [InlineData(4, false, "left", "bottom")]
    [InlineData(5, true, "left", "top")]
    [InlineData(6, true, "right", "top")]
    [InlineData(7, true, "right", "bottom")]
    [InlineData(8, true, "left", "bottom")]
    public async Task APhotoWithAnExifOrientation_ArrivesUpright(ushort orientation, bool turned, string column,
        string row)
    {
        // Stored 2400x1200 with only the top-left quadrant red: the orientation decides which corner of the upright
        // picture is red (6 = a portrait photo stored landscape, turned 90 degrees clockwise to view).
        var stored = TestImages.Jpeg(2400, 1200, TestImages.RedTopLeftQuadrant);
        var photo = TestImages.WithExifOrientation(stored, orientation);
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(photo) },
            "$.upload.photo");

        await scenario.RunAsync(config);

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal("image/jpeg", mediaType);
        var bytes = Convert.FromBase64String(data);
        Assert.True(Segments(bytes).AsSpan().IndexOf("Exif"u8) < 0, "the EXIF segment was sent");
        using var sent = TestImages.Decode(data);
        Assert.Equal(turned ? 784 : 1568, sent.Width);
        Assert.Equal(turned ? 1568 : 784, sent.Height);
        var redX = column == "left" ? sent.Width / 4 : sent.Width * 3 / 4;
        var redY = row == "top" ? sent.Height / 4 : sent.Height * 3 / 4;
        var red = sent.GetPixel(redX, redY);
        var opposite = sent.GetPixel(sent.Width - redX, sent.Height - redY);
        Assert.True(TestImages.IsNear(red, 255, 0, 0), $"the {row} {column} quadrant is {red}");
        Assert.True(TestImages.IsNear(opposite, 0, 0, 255), $"the opposite quadrant is {opposite}");
    }

    [Fact]
    public async Task ATruncatedLargePhoto_IsRefused_AndNothingIsSent()
    {
        var photo = TestImages.ReceiptPhoto();
        var cut = photo[..(photo.Length / 2)];
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(cut) },
            "$.upload.photo");

        var message = await AssertFailsWithoutCall(scenario, () => scenario.RunAsync(config));

        Assert.Contains("'$.upload.photo' is an incomplete image/jpeg", message);
    }

    [Fact]
    public async Task APngWithTransparency_IsFlattenedOnWhite_AndSentAsJpeg()
    {
        var png = TestImages.Png(2000, 1000, (canvas, width, height) =>
        {
            using var black = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(width / 4f, height / 4f, width / 2f, height / 2f, black);
        });
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(png) },
            "$.upload.photo");

        await scenario.RunAsync(config);

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal("image/jpeg", mediaType);
        using var sent = TestImages.Decode(data);
        Assert.Equal(1568, sent.Width);
        Assert.Equal(784, sent.Height);
        Assert.True(TestImages.IsNear(sent.GetPixel(20, 20), 255, 255, 255), $"corner is {sent.GetPixel(20, 20)}");
        Assert.True(TestImages.IsNear(sent.GetPixel(784, 392), 0, 0, 0), $"centre is {sent.GetPixel(784, 392)}");
    }

    [Fact]
    public async Task ALargeWebp_IsDownscaledToJpeg()
    {
        var webp = TestImages.Webp(3000, 2000);
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(webp) },
            "$.upload.photo");

        await scenario.RunAsync(config);

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal("image/jpeg", mediaType);
        using var sent = TestImages.Decode(data);
        Assert.Equal(1568, sent.Width);
        Assert.Equal(1045, sent.Height);
    }

    [Theory]
    [InlineData("jpeg")]
    [InlineData("png")]
    [InlineData("webp")]
    public async Task AnImageWithinTheLimit_IsSentByteForByte(string format)
    {
        var image = format switch
        {
            "jpeg" => TestImages.WithExifOrientation(TestImages.Jpeg(1568, 1000), 6),
            "png" => TestImages.Png(800, 600, TestImages.RedLeftBlueRight),
            _ => TestImages.Webp(1200, 1568)
        };
        var base64 = Convert.ToBase64String(image);
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = base64 }, "$.upload.photo");

        await scenario.RunAsync(config);

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal($"image/{format}", mediaType);
        Assert.Equal(base64, data);
    }

    [Fact]
    public async Task APdf_IsNeverTouched_WhileTheImageNextToItIsDownscaled()
    {
        var pdf = Convert.ToBase64String(AnthropicAiQueryGoldenScenario.ImageOnlyPdf(1));
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.ReceiptPhoto()), ["scan"] = pdf },
            "$.upload.photo", "$.upload.scan");

        await scenario.RunAsync(config);

        var content = UserContent(scenario);
        Assert.Equal("image/jpeg", ImageBlock(content[0]).MediaType);
        Assert.Equal("document", content[1]!["type"]!.GetValue<string>());
        Assert.Equal(pdf, content[1]!["source"]!["data"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task WithDownscalingOff_EveryImageIsSentUnchanged(int? maxImageDimension)
    {
        var base64 = Convert.ToBase64String(TestImages.ReceiptPhoto());
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = base64 }, "$.upload.photo");

        await scenario.RunAsync(config with
        {
            MaxImageDimension = maxImageDimension, MaxAttachmentBytes = 8 * 1024 * 1024
        });

        var (mediaType, data) = ImageBlock(UserContent(scenario)[0]);
        Assert.Equal("image/jpeg", mediaType);
        Assert.Equal(base64, data);
    }

    [Fact]
    public async Task WithDownscalingOff_TheUnchangedPhotoStillMeetsThePerItemLimit()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.ReceiptPhoto()) }, "$.upload.photo");

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxImageDimension = 0 }));

        Assert.Contains("exceed the limit maxAttachmentBytes", message);
    }

    [Fact]
    public async Task ThePerItemLimit_AppliesToTheDownscaledBytes_AndNamesBothSizes()
    {
        var photo = TestImages.ReceiptPhoto();
        var (scenario, config) = Receipt(new JsonObject { ["photo"] = Convert.ToBase64String(photo) },
            "$.upload.photo");

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxAttachmentBytes = 50_000 }));

        Assert.Contains("after downscaling (from " + photo.Length + " bytes)", message);
        Assert.Contains("maxAttachmentBytes = 50000", message);
    }

    [Fact]
    public async Task LlmQueryWithOpenAiCompatible_DownscalesTheImageToo()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.ReceiptPhoto()) }, "$.upload.photo");
        scenario.UseOpenAiCompatibleEndpoint(AnthropicAiQueryGoldenScenario.OpenAiText(Answer, 900, 20));

        await scenario.RunLlmQueryAsync(config, LlmProvider.OpenAiCompatible);

        var body = JsonNode.Parse(Assert.Single(scenario.ProviderBodies))!;
        var url = body["messages"]!.AsArray().Last()!["content"]!.AsArray()
            .Single(part => part!["type"]!.GetValue<string>() == "image_url")!["image_url"]!["url"]!
            .GetValue<string>();
        Assert.StartsWith("data:image/jpeg;base64,", url, StringComparison.Ordinal);
        using var sent = TestImages.Decode(url["data:image/jpeg;base64,".Length..]);
        Assert.Equal(1176, sent.Width);
        Assert.Equal(1568, sent.Height);
    }

    [Theory]
    [InlineData(-1, 85, "maxImageDimension")]
    [InlineData(1568, 0, "imageJpegQuality")]
    [InlineData(1568, 101, "imageJpegQuality")]
    public async Task AnInvalidImageOption_IsAConfigurationErrorNamingIt(int maxImageDimension, int quality,
        string option)
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.Jpeg(64, 48)) }, "$.upload.photo");

        var message = await AssertFailsWithoutCall(scenario,
            () => scenario.RunAsync(config with { MaxImageDimension = maxImageDimension, ImageJpegQuality = quality }));

        Assert.Contains(option, message);
    }

    [Fact]
    public void Load_LogsOriginalAndSentSizeAndDimensions_NeverTheContent()
    {
        var photo = Convert.ToBase64String(TestImages.ReceiptPhoto());
        var dataContext = A.Fake<IDataContext>();
        A.CallTo(() => dataContext.GetKind("$.photo")).Returns(DataKind.String);
        A.CallTo(() => dataContext.Get<string>("$.photo")).Returns(photo);
        var nodeContext = A.Fake<INodeContext>();
        var options = new LlmQueryOptions
        {
            NodeDisplayName = "AnthropicAiQuery@1", McpClientName = "test", DefaultSystemPrompt = "",
            AttachmentPaths = ["$.photo"]
        };

        var attachment = Assert.Single(LlmAttachmentLoader.Load(options, dataContext, nodeContext));

        var logged = Fake.GetCalls(nodeContext).SelectMany(call => call.Arguments).OfType<string>().ToList();
        var expected = $"Attachment '$.photo': image/jpeg, {attachment.Data.Length} bytes, 1176x1568 px, " +
                       $"downscaled from image/jpeg, {TestImages.ReceiptPhoto().Length} bytes, 3072x4096 px " +
                       "(maxImageDimension = 1568)";
        Assert.Contains(logged, line => line.Contains(expected, StringComparison.Ordinal));
        Assert.DoesNotContain(logged, line => line.Contains(photo[..16], StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANginx413HtmlAnswer_NamesTheIngress_TheStatusAndTheBodySize()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.Jpeg(64, 48)) }, "$.upload.photo");
        scenario.ProviderFailure = Nginx413;

        var error = await Assert.ThrowsAnyAsync<Exception>(() => scenario.RunCentralAsync(config));

        var bodyBytes = Encoding.UTF8.GetByteCount(Assert.Single(scenario.ProviderBodies));
        Assert.Contains("gateway/ingress at ai.example.test", error.Message);
        Assert.Contains("HTTP 413", error.Message);
        Assert.Contains($"The request body ({bodyBytes} bytes) is too large", error.Message);
        Assert.Contains("Response (text/html", error.Message);
        Assert.DoesNotContain("Anthropic API error", error.Message);
        Assert.DoesNotContain(AnthropicAiQueryGoldenScenario.GatewayToken, error.Message);
        Assert.True(Excerpt(error.Message).Length <= LlmIntermediaryError.MaxBodyCharacters);
    }

    [Fact]
    public async Task ANginx413HtmlAnswer_ToOpenAiCompatible_NamesTheIngressToo()
    {
        var (scenario, config) = Receipt(
            new JsonObject { ["photo"] = Convert.ToBase64String(TestImages.Jpeg(64, 48)) }, "$.upload.photo");
        scenario.UseOpenAiCompatibleEndpoint();
        scenario.ProviderFailure = Nginx413;

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            scenario.RunLlmQueryAsync(config, LlmProvider.OpenAiCompatible));

        var bodyBytes = Encoding.UTF8.GetByteCount(Assert.Single(scenario.ProviderBodies));
        Assert.Contains("gateway/ingress at llm.example.test", error.Message);
        Assert.Contains("HTTP 413", error.Message);
        Assert.Contains($"The request body ({bodyBytes} bytes) is too large", error.Message);
        Assert.DoesNotContain("Provider API error", error.Message);
        Assert.True(Excerpt(error.Message).Length <= LlmIntermediaryError.MaxBodyCharacters);
    }

    private static HttpResponseMessage Nginx413()
    {
        var html = "<html>\r\n<head><title>413 Request Entity Too Large</title></head>\r\n<body>\r\n" +
                   "<center><h1>413 Request Entity Too Large</h1></center>\r\n<hr><center>nginx</center>\r\n" +
                   string.Concat(Enumerable.Repeat("<!-- a padding to disable MSIE and Chrome friendly error page -->\r\n", 12)) +
                   "</body>\r\n</html>\r\n";
        return new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
        {
            ReasonPhrase = "Request Entity Too Large",
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };
    }

    /// <summary>The part of the message after "Response (…): ".</summary>
    private static string Excerpt(string message)
    {
        var start = message.IndexOf("): ", message.IndexOf("Response (", StringComparison.Ordinal),
            StringComparison.Ordinal);
        return message[(start + 3)..];
    }

    /// <summary>The marker payloads of a JPEG up to the image data (APPn, COM, …).</summary>
    private static byte[] Segments(byte[] jpeg)
    {
        var position = 2;
        var segments = new List<byte>();
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF && jpeg[position + 1] != 0xDA)
        {
            var length = (jpeg[position + 2] << 8) | jpeg[position + 3];
            segments.AddRange(jpeg.AsSpan(position + 4, Math.Max(0, length - 2)).ToArray());
            position += 2 + length;
        }

        return segments.ToArray();
    }
}

/// <summary>Runs alone: other tests decoding images at the same time would blur the measurement.</summary>
[CollectionDefinition(nameof(LlmImageDownscalerMemoryTests), DisableParallelization = true)]
public class LlmImageDownscalerMemoryCollection;

/// <summary>The downscaler keeps no native memory between calls.</summary>
[Collection(nameof(LlmImageDownscalerMemoryTests))]
public class LlmImageDownscalerMemoryTests
{
    [Fact]
    public void TwentyReceiptPhotosInARow_DoNotGrowNativeMemory()
    {
        // The OCR path once kept ~586 MB of unmanaged memory over 30 runs. A leaked decode bitmap of
        // this photo is 12.6 MB per run, so 20 runs would show more than 250 MB.
        var photo = TestImages.ReceiptPhoto();
        for (var i = 0; i < 2; i++)
        {
            LlmImageDownscaler.Process("$.photo", photo, "image/jpeg", 1568, 85);
        }

        var before = NativeBytes();
        for (var i = 0; i < 20; i++)
        {
            var result = LlmImageDownscaler.Process("$.photo", photo, "image/jpeg", 1568, 85);
            Assert.True(result.Downscaled);
        }

        var growth = NativeBytes() - before;
        Assert.True(growth < 64L * 1024 * 1024, $"native memory grew by {growth / 1024 / 1024} MB over 20 photos");
    }

    [Fact]
    public void TwentyLargePngsInARow_DoNotGrowNativeMemory()
    {
        // PNG has no scaled decoding: a 4000x3000 screenshot decodes at full size, 48 MB per call.
        var png = TestImages.Png(4000, 3000, TestImages.RedTopLeftQuadrant);
        for (var i = 0; i < 2; i++)
        {
            LlmImageDownscaler.Process("$.png", png, "image/png", 1568, 85);
        }

        var before = NativeBytes();
        for (var i = 0; i < 20; i++)
        {
            Assert.True(LlmImageDownscaler.Process("$.png", png, "image/png", 1568, 85).Downscaled);
        }

        var growth = NativeBytes() - before;
        Assert.True(growth < 64L * 1024 * 1024, $"native memory grew by {growth / 1024 / 1024} MB over 20 PNGs");
    }

    [Fact]
    public void APngAboveTheUnscaledPixelLimit_IsRefusedBeforeDecoding()
    {
        // 6000x4500 = 27 MP: below the JPEG limit, above the one for codecs without scaled decoding.
        var png = TestImages.Png(6000, 4500, TestImages.RedTopLeftQuadrant);

        var error = Assert.Throws<InvalidOperationException>(() =>
            LlmImageDownscaler.Process("$.png", png, "image/png", 1568, 85));

        Assert.Contains($"above the limit of {LlmImageDownscaler.MaxUnscaledDecodedPixels} pixels", error.Message);
    }

    /// <summary>
    /// Private memory minus the managed heap's committed memory, after a full collection. Not the working set: committed
    /// memory of the heap need not be in it, so a heap that shrinks during the measurement would look like native growth
    /// (AB#11232).
    /// </summary>
    private static long NativeBytes()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // Aggressive: gives everything back that is free, so that the committed size read below is still true.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh();
        return process.PrivateMemorySize64 - GC.GetGCMemoryInfo().TotalCommittedBytes;
    }
}
