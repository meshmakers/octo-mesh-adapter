using System.Net;
using System.Text;
using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Microsoft.Extensions.AI;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     The chat client of the Anthropic Messages API on its own: what it sends for the chat types the
///     engine hands it, and what it makes of the API's answers. The requests of whole node runs are
///     pinned by <see cref="AnthropicAiQueryNodeGoldenRequestTests" />; these tests name the rules one
///     by one.
/// </summary>
public class AnthropicMessagesChatClientTests
{
    private const string TextAnswer =
        """{"content":[{"type":"text","text":"Hello"}],"stop_reason":"end_turn","usage":{"input_tokens":11,"output_tokens":7,"cache_read_input_tokens":5,"cache_creation_input_tokens":3}}""";

    private const string SamplingRefusal =
        """{"type":"error","error":{"type":"invalid_request_error","message":"`temperature` is deprecated for this model."}}""";

    private readonly Wire _wire = new();
    private readonly IHttpClientFactory _factory = A.Fake<IHttpClientFactory>();

    public AnthropicMessagesChatClientTests()
    {
        A.CallTo(() => _factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_wire, false));
    }

    private AnthropicMessagesChatClient Client() => new(_factory, "the-api-key");

    private static ChatOptions Options() => new()
    {
        ModelId = "claude-test",
        MaxOutputTokens = 100,
        Temperature = 0.1f
    };

    [Fact]
    public async Task APlainPrompt_IsOnePostWithKeyVersionAndTheKnownBody()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var options = Options();
        options.Instructions = "Be brief.";

        using var client = Client();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options,
            TestContext.Current.CancellationToken);

        var request = Assert.Single(_wire.Requests);
        Assert.Equal("POST https://api.anthropic.com/v1/messages", request.Line);
        Assert.Equal("the-api-key", request.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
        Assert.Equal(
            """{"model":"claude-test","max_tokens":100,"temperature":0.1,"messages":[{"role":"user","content":"Hi"}],"system":[{"type":"text","text":"Be brief.","cache_control":{"type":"ephemeral"}}]}""",
            request.Body);
        A.CallTo(() => _factory.CreateClient(AnthropicMessagesChatClient.HttpClientName)).MustHaveHappenedOnceExactly();

        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal("Hello", response.Text);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.1)]
    [InlineData(0.2)]
    [InlineData(0.3)]
    [InlineData(0.7)]
    [InlineData(1.0)]
    public void ATemperature_ReachesTheWireAsItWasConfigured(double configured)
    {
        // The chat types carry the temperature as a float; widening it would send 0.1 as 0.10000000149011612.
        Assert.Equal(configured, AnthropicMessagesChatClient.ToWireTemperature((float)configured));
    }

    [Fact]
    public async Task TheExactTemperatureOfTheCaller_WinsOverTheFloat()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var options = Options();
        options.Temperature = (float)0.123456789;
        options.AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [LlmQueryEngine.ExactTemperatureProperty] = 0.123456789
        };

        using var client = Client();
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options,
            TestContext.Current.CancellationToken);

        Assert.Contains("\"temperature\":0.123456789,", _wire.Requests[0].Body);
    }

    [Fact]
    public async Task ATextPartWithACacheBreakpoint_IsSentAsBlocks_TheMarkedOneWithCacheControl()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var message = new ChatMessage(ChatRole.User,
        [
            new TextContent("the source")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [LlmQueryEngine.CacheBreakpointProperty] = true
                }
            },
            new TextContent("the question")
        ]);

        using var client = Client();
        await client.GetResponseAsync([message], Options(), TestContext.Current.CancellationToken);

        Assert.Contains(
            """messages":[{"role":"user","content":[{"type":"text","text":"the source","cache_control":{"type":"ephemeral"}},{"type":"text","text":"the question"}]}]""",
            _wire.Requests[0].Body);
    }

    [Fact]
    public async Task AToolRound_IsReplayedAsDelivered_AndTheResultsFollowAsUserBlocks()
    {
        const string assistantContent =
            """[{"type":"text","text":"Let me look."},{"type":"tool_use","id":"toolu_1","name":"search","input":{"query":"offen","limit":5}},{"type":"tool_use","id":"toolu_2","name":"count","input":{}}]""";
        _wire.Answers.Enqueue($$"""{"content":{{assistantContent}},"stop_reason":"tool_use"}""");
        _wire.Answers.Enqueue(TextAnswer);

        using var client = Client();
        var messages = new List<ChatMessage> { new(ChatRole.User, "Q") };
        var first = await client.GetResponseAsync(messages, Options(), TestContext.Current.CancellationToken);

        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        var calls = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Equal(["toolu_1", "toolu_2"], calls.Select(c => c.CallId));
        Assert.Equal(["search", "count"], calls.Select(c => c.Name));
        Assert.Equal(["query", "limit"], calls[0].Arguments!.Keys);
        Assert.Equal("offen", ((JsonElement)calls[0].Arguments!["query"]!).GetString());
        Assert.Empty(calls[1].Arguments!);

        messages.AddRange(first.Messages);
        messages.Add(new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("toolu_1", "3 hits"),
            new FunctionResultContent("toolu_2", "Error: boom") { Exception = new InvalidOperationException("boom") }
        ]));
        await client.GetResponseAsync(messages, Options(), TestContext.Current.CancellationToken);

        Assert.Contains(
            """messages":[{"role":"user","content":"Q"},{"role":"assistant","content":""" + assistantContent +
            """},{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"3 hits"},{"type":"tool_result","tool_use_id":"toolu_2","is_error":true,"content":"Error: boom"}]}]""",
            _wire.Requests[1].Body);
        // One HTTP client serves every round of a chat client.
        A.CallTo(() => _factory.CreateClient(A<string>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task AHistoryEntryThatCallsItselfTool_IsStillText_AndKeepsItsRole()
    {
        _wire.Answers.Enqueue(TextAnswer);

        using var client = Client();
        await client.GetResponseAsync(
            [new ChatMessage(new ChatRole("tool"), "from the history"), new ChatMessage(ChatRole.User, "Q")],
            Options(), TestContext.Current.CancellationToken);

        Assert.Contains(
            """messages":[{"role":"tool","content":"from the history"},{"role":"user","content":"Q"}]""",
            _wire.Requests[0].Body);
    }

    [Fact]
    public async Task ToolDeclarations_BecomeAnthropicTools_TheLastOneWithTheCacheBreakpoint()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var options = Options();
        options.Tools =
        [
            AIFunctionFactory.CreateDeclaration("search", "Finds things",
                JsonSerializer.SerializeToElement(new { type = "object", properties = new { query = new { type = "string" } } })),
            AIFunctionFactory.CreateDeclaration("count", "",
                JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }))
        ];

        using var client = Client();
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], options,
            TestContext.Current.CancellationToken);

        Assert.EndsWith(
            ""","tools":[{"name":"search","description":"Finds things","input_schema":{"type":"object","properties":{"query":{"type":"string"}}}},{"name":"count","description":"","input_schema":{"type":"object","properties":{}},"cache_control":{"type":"ephemeral"}}]}""",
            _wire.Requests[0].Body);
    }

    [Fact]
    public async Task AJsonSchemaResponseFormat_IsSentAsOutputConfig_Unchanged()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var options = Options();
        using var schema = JsonDocument.Parse(
            """{"type":"object","properties":{"total":{"type":"number"}},"required":["total"],"additionalProperties":false}""");
        options.ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone());

        using var client = Client();
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], options,
            TestContext.Current.CancellationToken);

        Assert.Contains(
            """output_config":{"format":{"type":"json_schema","schema":{"type":"object","properties":{"total":{"type":"number"}},"required":["total"],"additionalProperties":false}}}""",
            _wire.Requests[0].Body);
    }

    [Fact]
    public async Task AnAnswerCutAtTheTokenLimit_EndsWithLength()
    {
        _wire.Answers.Enqueue("""{"content":[{"type":"text","text":"{\"a\":"}],"stop_reason":"max_tokens"}""");

        using var client = Client();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
            TestContext.Current.CancellationToken);

        Assert.Equal(ChatFinishReason.Length, response.FinishReason);
    }

    [Fact]
    public async Task Usage_FollowsTheConventionOfTheChatTypes_AndSumsUpInTheAccumulatorAsBefore()
    {
        _wire.Answers.Enqueue(TextAnswer);

        using var client = Client();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
            TestContext.Current.CancellationToken);

        Assert.NotNull(response.Usage);
        // All input: 11 uncached + 5 read from the cache + 3 written to it.
        Assert.Equal(19, response.Usage.InputTokenCount);
        Assert.Equal(7, response.Usage.OutputTokenCount);
        Assert.Equal(5, response.Usage.CachedInputTokenCount);
        Assert.Equal(3, response.Usage.AdditionalCounts![AiUsageAccumulator.CacheCreationInputTokensCount]);

        // The accumulator reads the same numbers from the chat types as it did from the API answer.
        var fromChatTypes = new AiUsageAccumulator();
        fromChatTypes.Add(response.Usage);
        var fromTheAnswer = new AiUsageAccumulator();
        fromTheAnswer.Add(JsonSerializer.Deserialize<JsonElement>(TextAnswer));
        Assert.Equal(fromTheAnswer.ToJson("claude-test").ToJsonString(), fromChatTypes.ToJson("claude-test").ToJsonString());
    }

    [Fact]
    public async Task AnAnswerWithoutUsage_StillCountsAsACall()
    {
        _wire.Answers.Enqueue("""{"content":[{"type":"text","text":"Hello"}],"stop_reason":"end_turn"}""");

        using var client = Client();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
            TestContext.Current.CancellationToken);

        Assert.Null(response.Usage);
        var usage = new AiUsageAccumulator();
        usage.Add(response.Usage);
        Assert.Equal(1, usage.Calls);
        Assert.Equal(0, usage.InputTokens);
    }

    [Fact]
    public async Task ARefusedRequest_ThrowsTheClassifiedError()
    {
        _wire.Answers.Enqueue("""{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""");
        _wire.Status = HttpStatusCode.TooManyRequests;

        using var client = Client();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));

        Assert.Contains("rate limit", exception.Message);
        Assert.Contains("HTTP 429", exception.Message);
        Assert.Contains("retry later", exception.Message);
        Assert.Equal(
            AnthropicMessagesChatClient.BuildAnthropicApiErrorMessage(HttpStatusCode.TooManyRequests,
                """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}"""),
            exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "text/html",
        "<html><head><title>413 Request Entity Too Large</title></head><body><center>nginx</center></body></html>")]
    [InlineData(HttpStatusCode.BadGateway, "text/plain", "upstream connect error")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "application/json", """{"message":"no healthy upstream"}""")]
    public async Task AnAnswerWithoutAnAnthropicError_NamesTheGatewayOrIngress(HttpStatusCode status,
        string contentType, string body)
    {
        // An nginx 413 page is not an Anthropic API error; the message names host, status and body size.
        _wire.Answers.Enqueue(body);
        _wire.Status = status;
        _wire.ContentType = contentType;

        using var client = Client();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));

        var sentBytes = Encoding.UTF8.GetByteCount(Assert.Single(_wire.Requests).Body);
        Assert.StartsWith(status == HttpStatusCode.RequestEntityTooLarge
                ? "The request was refused by a gateway/ingress at api.anthropic.com (HTTP 413"
                : $"The request was answered with HTTP {(int)status} ",
            exception.Message, StringComparison.Ordinal);
        Assert.Contains("gateway/ingress at api.anthropic.com", exception.Message, StringComparison.Ordinal);
        if (status != HttpStatusCode.RequestEntityTooLarge)
        {
            // Only the intermediary's 413 proves the provider never saw the request.
            Assert.DoesNotContain("before it reached", exception.Message, StringComparison.Ordinal);
            Assert.Contains("whether the Anthropic API received it is unknown", exception.Message,
                StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Anthropic API error", exception.Message);
        Assert.Contains($"Response ({contentType}; charset=utf-8): {body}", exception.Message);
        Assert.Contains(status == HttpStatusCode.RequestEntityTooLarge
            ? $"The request body ({sentBytes} bytes) is too large for it."
            : $"The request body was {sentBytes} bytes.", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""")]
    [InlineData((HttpStatusCode)529, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 250000 tokens > 200000 maximum"}}""")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, """{"type":"error","error":{"type":"request_too_large","message":"Request exceeds the maximum allowed number of bytes."}}""")]
    public async Task AnAnthropicJsonError_KeepsItsMessage(HttpStatusCode status, string body)
    {
        _wire.Answers.Enqueue(body);
        _wire.Status = status;

        using var client = Client();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));

        Assert.Equal(AnthropicMessagesChatClient.BuildAnthropicApiErrorMessage(status, body), exception.Message);
    }

    [Fact]
    public void ALongIntermediaryAnswer_IsCutTo500Characters()
    {
        var message = LlmIntermediaryError.BuildMessage("the Anthropic API", "ai.example.test",
            HttpStatusCode.RequestEntityTooLarge, "Request Entity Too Large", 1_234_567, "text/html",
            "<html>" + new string('x', 2000) + "</html>");

        var excerpt = message[(message.IndexOf("Response (text/html): ", StringComparison.Ordinal) + 22)..];
        Assert.Equal(LlmIntermediaryError.MaxBodyCharacters, excerpt.Length);
        Assert.EndsWith("…", excerpt, StringComparison.Ordinal);
        Assert.Contains("(HTTP 413 Request Entity Too Large)", message);
        Assert.Contains("The request body (1234567 bytes) is too large for it.", message);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"type":"api_error","message":"x"}}""", true)]
    [InlineData("""{"error":{"message":"boom","type":"server_error"}}""", true)]
    [InlineData("""{"error":"model not found"}""", true)]
    [InlineData("""{"object":"error","message":"temperature must be within [0, 2]","type":"BadRequestError","param":null,"code":400}""", true)]
    [InlineData("""{"object":"error","message":"x"}""", true)]
    [InlineData("""{"message":"x","type":"BadRequestError"}""", true)]
    [InlineData("""[{"error":{"code":400,"message":"x","status":"INVALID_ARGUMENT"}}]""", true)]
    [InlineData("""[{"error":"x"}]""", true)]
    [InlineData("""[{"error":{"message":"x"}},{"error":{"message":"y"}}]""", false)]
    [InlineData("""["x"]""", false)]
    [InlineData("""[{"message":"no healthy upstream"}]""", false)]
    [InlineData("[]", false)]
    [InlineData("""{"message":"no healthy upstream"}""", false)]
    [InlineData("<html>413</html>", false)]
    [InlineData("", false)]
    public void ProviderErrorEnvelope_IsRecognised(string body, bool expected)
    {
        Assert.Equal(expected, LlmIntermediaryError.IsProviderErrorEnvelope(body));
    }

    [Theory]
    [InlineData("model")]
    [InlineData("limit")]
    public async Task WithoutModelOrLimit_NothingIsSent(string missing)
    {
        var options = Options();
        switch (missing)
        {
            case "model": options.ModelId = null; break;
            default: options.MaxOutputTokens = null; break;
        }

        using var client = Client();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], options,
                TestContext.Current.CancellationToken));

        Assert.Empty(_wire.Requests);
    }

    [Fact]
    public async Task WithoutATemperature_TheBodyCarriesNoTemperatureKey()
    {
        _wire.Answers.Enqueue(TextAnswer);
        var options = Options();
        options.Temperature = null;
        // An exact value without a temperature is not a temperature either.
        options.AdditionalProperties = new AdditionalPropertiesDictionary { ["temperature"] = 0.4 };

        using var client = Client();
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options,
            TestContext.Current.CancellationToken);

        Assert.Equal(
            """{"model":"claude-test","max_tokens":100,"messages":[{"role":"user","content":"Hi"}]}""",
            Assert.Single(_wire.Requests).Body);
    }

    [Theory]
    [InlineData("https://my-resource.services.ai.azure.com/anthropic",
        "https://my-resource.services.ai.azure.com/anthropic/v1/messages")]
    [InlineData("https://my-resource.services.ai.azure.com/anthropic/",
        "https://my-resource.services.ai.azure.com/anthropic/v1/messages")]
    [InlineData("https://gateway.example.test", "https://gateway.example.test/v1/messages")]
    [InlineData("http://localhost:8080/", "http://localhost:8080/v1/messages")]
    public async Task ABaseUrl_IsWhereTheRequestGoes_WithTheKey(string baseUrl, string expected)
    {
        _wire.Answers.Enqueue(TextAnswer);

        using var client = new AnthropicMessagesChatClient(_factory, "the-api-key", new Uri(baseUrl));
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(),
            TestContext.Current.CancellationToken);

        var request = Assert.Single(_wire.Requests);
        Assert.Equal($"POST {expected}", request.Line);
        Assert.Equal("the-api-key", request.Headers["x-api-key"]);
    }

    [Fact]
    public async Task ARefusedTemperature_IsThrownAsASamplingRejection()
    {
        _wire.Status = HttpStatusCode.BadRequest;
        _wire.Answers.Enqueue(SamplingRefusal);

        using var client = Client();
        var exception = await Assert.ThrowsAsync<LlmSamplingRejectedException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));

        Assert.IsType<HttpRequestException>(exception, exactMatch: false);
        Assert.Contains("HTTP 400", exception.Message);
        Assert.Equal("invalid_request_error: `temperature` is deprecated for this model.",
            exception.ProviderError);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""")]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"messages: roles must alternate"}}""")]
    [InlineData("""{"type":"error","error":{"type":"authentication_error","message":"temperature"}}""")]
    [InlineData("temperature is not supported")]
    [InlineData("")]
    public async Task AnyOtherBadRequest_StaysAPlainHttpRequestException(string body)
    {
        _wire.Status = HttpStatusCode.BadRequest;
        _wire.Answers.Enqueue(body);

        using var client = Client();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));

        Assert.IsNotType<LlmSamplingRejectedException>(exception);
    }

    [Fact]
    public async Task ARefusalNamingTheTemperature_WithoutATemperatureSent_IsNoSamplingRejection()
    {
        // Nothing to leave out: a retry would send the same request again.
        _wire.Status = HttpStatusCode.BadRequest;
        _wire.Answers.Enqueue(SamplingRefusal);
        var options = Options();
        options.Temperature = null;

        using var client = Client();
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "Q")], options,
                TestContext.Current.CancellationToken));

        Assert.IsNotType<LlmSamplingRejectedException>(exception);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public void ARedirect_IsNamedAsSuch(HttpStatusCode status)
    {
        var message = AnthropicMessagesChatClient.BuildAnthropicApiErrorMessage(status, "");

        Assert.Contains("redirect", message);
        Assert.Contains($"HTTP {(int)status}", message);
        Assert.Contains("configure the endpoint that answers", message);
    }

    [Fact]
    public void Streaming_IsNotOffered()
    {
        using var client = Client();

        Assert.Throws<NotSupportedException>(() =>
            client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Q")], Options(),
                TestContext.Current.CancellationToken));
        Assert.Same(client, client.GetService(typeof(AnthropicMessagesChatClient)));
        Assert.Null(client.GetService(typeof(HttpClient)));
    }

    private sealed record SentRequest(string Line, Dictionary<string, string> Headers, string Body);

    private sealed class Wire : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];
        public Queue<string> Answers { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string ContentType { get; set; } = "application/json";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest($"{request.Method} {request.RequestUri}",
                request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value)), body));
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(Answers.Dequeue(), Encoding.UTF8, ContentType)
            };
        }
    }
}
