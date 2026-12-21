using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.Options;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     <c>McpToolCall@1</c> (AB#8658) against a scripted MCP endpoint. The real-server conformance test is
///     <c>McpToolCallNodeIntegrationTests</c> (in-process ModelContextProtocol server).
/// </summary>
public partial class McpToolCallNodeTests : NodeTestBase
{
    private const string Token = "eyJ.curator-token.sig";
    private const string AccountName = "knowledge-curator";

    /// <summary>Scripted MCP endpoint: answers by JSON-RPC method and records every request.</summary>
    private sealed class FakeMcpServer : HttpMessageHandler
    {
        public List<(string Method, string? Authorization, string? SessionId, JsonNode? Body)> Requests { get; } = [];
        public Func<JsonNode, HttpResponseMessage>? OnToolsCall { get; set; }
        public HttpStatusCode InitializeStatus { get; set; } = HttpStatusCode.OK;
        public (string ContentType, string Body)? InitializeBody { get; set; }
        public Action<HttpRequestMessage>? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            OnRequest?.Invoke(request);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var method = body?["method"]?.GetValue<string>() ?? "?";
            Requests.Add((method, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Mcp-Session-Id", out var s) ? s.First() : null, body));

            switch (method)
            {
                case "initialize":
                    var init = InitializeStatus == HttpStatusCode.OK
                        ? Json(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{"tools":{}},"serverInfo":{"name":"fake","version":"1"}}}""")
                        : InitializeBody is { } initAnswer
                            ? new HttpResponseMessage(InitializeStatus)
                            {
                                Content = new StringContent(initAnswer.Body, Encoding.UTF8, initAnswer.ContentType)
                            }
                            : new HttpResponseMessage(InitializeStatus);
                    init.Headers.Add("Mcp-Session-Id", "session-1");
                    return init;
                case "notifications/initialized":
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                case "tools/call":
                    return OnToolsCall?.Invoke(body!) ?? Json(HttpStatusCode.OK, ToolResult("""{"ok":true}"""));
                default:
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    private static string ToolResult(string text, bool isError = false) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["result"] = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                ["isError"] = isError
            }
        }.ToJsonString();

    private sealed record Harness(
        McpToolCallNode Node,
        IDataContext DataContext,
        INodeContext NodeContext,
        NodeDelegate Next,
        FakeMcpServer Server,
        IServiceAccountTokenService TokenService,
        IGlobalConfiguration GlobalConfiguration,
        IPipelineLogger Logger,
        Dictionary<string, (string? Type, string Json)> Configurations);

    private const string AiConfigurationType = "System.Communication/AiConfiguration";
    private const string ServiceAccountType = "System.Communication/ServiceAccountConfiguration";
    private const string InstallationMcpUrl = "https://mcp.example.test";

    private static readonly Guid ExecutionId = Guid.Parse("4f0c2a8e-7d1b-4c3a-9e5f-1a2b3c4d5e6f");

    private Harness Prepare(McpToolCallNodeConfiguration config, string? token = Token,
        JsonObject? arguments = null, Guid? executionId = null, string? allowList = InstallationMcpUrl)
    {
        var server = new FakeMcpServer();
        var factory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => factory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(server, false));

        var tokenService = A.Fake<IServiceAccountTokenService>();
        A.CallTo(() => tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).Returns(token);

        var configurations = new Dictionary<string, (string? Type, string Json)>(StringComparer.OrdinalIgnoreCase)
        {
            ["AiConfig"] = (AiConfigurationType, """{"apiKey":"x","mcpServerUrl":"https://mcp.example.test/"}"""),
            [AccountName] = (ServiceAccountType, """{"clientId":"knowledge-curator"}""")
        };
        var globalConfiguration = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => globalConfiguration.IsDefined(A<string>._))
            .ReturnsLazily((string name) => configurations.ContainsKey(name));
        A.CallTo(() => globalConfiguration.GetRawJson(A<string>._))
            .ReturnsLazily((string name) => configurations[name].Json);
        A.CallTo(() => globalConfiguration.GetConfigurationTypeId(A<string>._))
            .ReturnsLazily((string name) => configurations.TryGetValue(name, out var entry) && entry.Type != null
                ? new RtCkId<CkTypeId>(entry.Type)
                : null);

        var etlContext = A.Fake<IMeshEtlContext>();
        A.CallTo(() => etlContext.TenantId).Returns("tenant1");
        A.CallTo(() => etlContext.GlobalConfiguration).Returns(globalConfiguration);
        A.CallTo(() => etlContext.PipelineExecutionId).Returns(executionId ?? ExecutionId);

        var (dataContext, nodeContext, next, logger) = PrepareTestWithLogger(config);
        A.CallTo(() => dataContext.GetKind("$.args")).Returns(arguments == null ? DataKind.Undefined : DataKind.Object);
        A.CallTo(() => dataContext.Get<JsonNode>("$.args")).Returns(arguments);
        A.CallTo(() => dataContext.GetKind("$.toolChoice")).Returns(DataKind.String);
        A.CallTo(() => dataContext.Get<string>("$.toolChoice")).Returns("knowledge_delete_everything");

        var adapterConfiguration = Microsoft.Extensions.Options.Options.Create(
            new MeshAdapterConfiguration { McpServerAllowList = allowList });
        var node = new McpToolCallNode(next, etlContext, factory, tokenService, adapterConfiguration);
        return new Harness(node, dataContext, nodeContext, next, server, tokenService, globalConfiguration, logger,
            configurations);
    }

    private static McpToolCallNodeConfiguration Config() => new()
    {
        AllowedTools = ["knowledge_upsert_page", "knowledge_link"],
        ToolName = "knowledge_upsert_page",
        ArgumentsPath = "$.args",
        AiConfigurationName = "AiConfig",
        McpServiceAccountConfigName = AccountName,
        TargetPath = "$.result"
    };

    private static JsonObject PageArgs() => new() { ["title"] = "Netzlaufwerk", ["markdown"] = "# A" };

    // ---- AC1: allowlisted call, service identity, structured result ----

    [Fact]
    public async Task AllowedTool_IsCalledWithTheArgumentsAsTheServiceAccount_AndTheResultIsWritten()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK, ToolResult("""{"rtId":"670000000000000000000001","version":3}"""));

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        Assert.Equal(["initialize", "notifications/initialized", "tools/call"], h.Server.Requests.Select(r => r.Method));
        Assert.All(h.Server.Requests, r => Assert.Equal($"Bearer {Token}", r.Authorization));
        // The session id handed out on initialize travels with every later request.
        Assert.All(h.Server.Requests.Skip(1), r => Assert.Equal("session-1", r.SessionId));

        var call = h.Server.Requests[2].Body!["params"]!;
        Assert.Equal("knowledge_upsert_page", call["name"]!.GetValue<string>());
        Assert.Equal("Netzlaufwerk", call["arguments"]!["title"]!.GetValue<string>());

        A.CallTo(() => h.TokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, AccountName,
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        Assert.True(Matches(written), "unexpected result written: " + written);

        static bool Matches(object? o) => o is JsonObject && ((JsonObject)o!)["version"]!.GetValue<int>() == 3;
        VerifyNextCalled(h.Next, h.DataContext, h.NodeContext);
    }

    [Fact]
    public async Task Endpoint_IsTheAiConfigurationUrl_WithTheTenant()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        Uri? requested = null;
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK, ToolResult("{}"));
        h.Server.OnRequest = r => requested ??= r.RequestUri;

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        Assert.Equal("https://mcp.example.test/tenant1/mcp", requested!.ToString());
    }

    [Fact]
    public async Task StructuredContent_WinsOverTheText()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"ignored"}],"structuredContent":{"rtId":"x"}}}""");

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        Assert.True(Matches(written), "unexpected result written: " + written);

        static bool Matches(object? o) => o is JsonObject && ((JsonObject)o!)["rtId"]!.GetValue<string>() == "x";
    }

    [Fact]
    public async Task SseAnswer_WithANotificationFirst_IsRead()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Sse(
            "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
            $"event: message\ndata: {ToolResult("""{"done":true}""")}\n\n");

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        Assert.True(Matches(written), "unexpected result written: " + written);

        static bool Matches(object? o) => o is JsonObject && ((JsonObject)o!)["done"]!.GetValue<bool>();
    }

    [Fact]
    public async Task PlainTextResult_IsWrittenAsText()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK, ToolResult("Page saved."));

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        Assert.True(Matches(written), "unexpected result written: " + written);

        static bool Matches(object? o) => o is JsonValue && ((JsonValue)o!).GetValue<string>() == "Page saved.";
    }

    // ---- AB#8703: the pipeline execution id as a tool argument ----

    [Fact]
    public async Task ExecutionIdArgument_WritesTheCurrentExecutionIdIntoTheNamedArgument()
    {
        var h = Prepare(Config() with { ExecutionIdArgument = "runRef" }, arguments: PageArgs());

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var arguments = h.Server.Requests.Single(r => r.Method == "tools/call").Body!["params"]!["arguments"]!;
        Assert.Equal("4f0c2a8e-7d1b-4c3a-9e5f-1a2b3c4d5e6f", arguments["runRef"]!.GetValue<string>());
        Assert.Equal("Netzlaufwerk", arguments["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExecutionIdArgument_ReplacesAValueFromArgumentsPath_AndLeavesTheDataContextUnchanged()
    {
        var args = PageArgs();
        args["runRef"] = "knowledge-generate-agentic/interim";
        var h = Prepare(Config() with { ExecutionIdArgument = "runRef" }, arguments: args);

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var sent = h.Server.Requests.Single(r => r.Method == "tools/call").Body!["params"]!["arguments"]!;
        Assert.Equal(ExecutionId.ToString(), sent["runRef"]!.GetValue<string>());
        // The arguments are a detached copy: the data context keeps its own value.
        Assert.Equal("knowledge-generate-agentic/interim", args["runRef"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExecutionIdArgument_WorksWithoutArgumentsPath()
    {
        var h = Prepare(Config() with { ArgumentsPath = null, ExecutionIdArgument = "runRef" });

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var sent = h.Server.Requests.Single(r => r.Method == "tools/call").Body!["params"]!["arguments"]!.AsObject();
        Assert.Equal(ExecutionId.ToString(), Assert.Single(sent).Value!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutExecutionIdArgument_TheArgumentsAreSentUnchanged()
    {
        var h = Prepare(Config(), arguments: PageArgs());

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var sent = h.Server.Requests.Single(r => r.Method == "tools/call").Body!["params"]!["arguments"]!.AsObject();
        Assert.Equal(["title", "markdown"], sent.Select(p => p.Key));
    }

    [Fact]
    public async Task ExecutionIdArgument_WithoutAnExecutionId_SendsTheArgumentUnchanged_AndWarns()
    {
        var args = PageArgs();
        args["runRef"] = "interim";
        var h = Prepare(Config() with { ExecutionIdArgument = "runRef" }, arguments: args, executionId: Guid.Empty);

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var sent = h.Server.Requests.Single(r => r.Method == "tools/call").Body!["params"]!["arguments"]!;
        Assert.Equal("interim", sent["runRef"]!.GetValue<string>());
        A.CallTo(() => h.Logger.Warning(A<string>._, A<string>._, A<string>.That.Contains("No pipeline execution id"),
            A<object[]>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" runRef")]
    public async Task ExecutionIdArgument_ThatNamesNoArgument_IsAConfigurationError_BeforeAnyCall(string name)
    {
        var h = Prepare(Config() with { ExecutionIdArgument = name, ContinueOnError = true }, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'executionIdArgument' must name a tool argument", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    // ---- AC2: allowlist before any call ----

    [Fact]
    public async Task ToolNotInTheAllowlist_FailsBeforeAnyTokenOrNetworkCall()
    {
        var config = Config() with { ToolName = "delete_entities" };
        var h = Prepare(config, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'delete_entities' is not in this node's allowedTools", ex.Message);
        Assert.Empty(h.Server.Requests);
        A.CallTo(() => h.TokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        VerifyNextNotCalled(h.Next, h.DataContext, h.NodeContext);
    }

    [Fact]
    public async Task ToolNameFromTheDataContext_IsCheckedAgainstTheAllowlist_AndContinueOnErrorDoesNotApply()
    {
        var config = Config() with { ToolName = null, ToolNamePath = "$.toolChoice", ContinueOnError = true };
        var h = Prepare(config, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'knowledge_delete_everything' is not in this node's allowedTools", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    [Fact]
    public async Task AllowlistMatch_IsCaseSensitive()
    {
        var h = Prepare(Config() with { ToolName = "Knowledge_Upsert_Page" }, arguments: PageArgs());

        await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Empty(h.Server.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task EmptyAllowlist_IsAConfigurationError(string entry)
    {
        var h = Prepare(Config() with { AllowedTools = entry.Length == 0 ? [] : [entry] }, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'allowedTools' is required", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    [Fact]
    public async Task ToolNameAndToolNamePathTogether_IsAConfigurationError()
    {
        var h = Prepare(Config() with { ToolNamePath = "$.toolChoice" }, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("exactly one of 'toolName' and 'toolNamePath'", ex.Message);
    }

    [Fact]
    public async Task ArgumentsThatAreNotAnObject_FailBeforeAnyCall()
    {
        var h = Prepare(Config());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'argumentsPath' $.args does not resolve to a JSON object", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    // ---- Identity: fail-closed ----

    [Fact]
    public async Task NoServiceAccount_IsAConfigurationError()
    {
        var h = Prepare(Config() with { McpServiceAccountConfigName = null }, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("'mcpServiceAccountConfigName' is required", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    [Fact]
    public async Task NoToken_NeverSendsAnUnauthenticatedRequest()
    {
        var h = Prepare(Config(), token: null, arguments: PageArgs());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("No access token could be acquired via ServiceAccountConfiguration 'knowledge-curator'", ex.Message);
        Assert.Empty(h.Server.Requests);
    }

    // ---- AC3: MCP errors surface with code and message ----

    [Fact]
    public async Task JsonRpcError_FailsTheNodeWithTheMcpCodeAndMessage()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","id":2,"error":{"code":-32602,"message":"Invalid params: title is required"}}""");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("MCP error -32602", ex.Message);
        Assert.Contains("Invalid params: title is required", ex.Message);
        VerifyNextNotCalled(h.Next, h.DataContext, h.NodeContext);
    }

    [Fact]
    public async Task ToolErrorResult_FailsTheNodeWithTheToolsMessage()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK,
            ToolResult("""{"error":{"code":"CONTENT_GUARD","message":"Content looks like a credential"}}""", isError: true));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("MCP tool 'knowledge_upsert_page' returned an error", ex.Message);
        Assert.Contains("CONTENT_GUARD", ex.Message);
        Assert.Contains("Content looks like a credential", ex.Message);
    }

    [Fact]
    public async Task HttpErrorWithoutJsonRpc_NamesTheStatus()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.InitializeStatus = HttpStatusCode.Unauthorized;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("MCP server answered initialize with HTTP 401", ex.Message);
        Assert.Single(h.Server.Requests);
    }

    private const string BodyMarker = "BODY-MARKER-never-quoted";

    [Theory]
    [InlineData("initialize", 401, "text/html", "<html>login required " + BodyMarker + "</html>", "HTTP 401")]
    [InlineData("tools/call", 502, "text/html", "<html>bad gateway " + BodyMarker + "</html>", "HTTP 502")]
    [InlineData("tools/call", 200, "text/html", "<html>a portal page " + BodyMarker + "</html>", "no JSON-RPC result")]
    public async Task AnAnswerWithoutJsonRpc_IsNamedByStatusTypeAndLength_NeverByItsBody(string step, int status,
        string contentType, string body, string named)
    {
        foreach (var continueOnError in new[] { false, true })
        {
            var h = Prepare(Config() with { ContinueOnError = continueOnError }, arguments: PageArgs());
            if (step == "initialize")
            {
                h.Server.InitializeStatus = (HttpStatusCode)status;
                h.Server.InitializeBody = (contentType, body);
            }
            else
            {
                h.Server.OnToolsCall = _ => new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StringContent(body, Encoding.UTF8, contentType)
                };
            }

            var text = await FailureTextAsync(h, continueOnError);
            Assert.Contains(named, text);
            Assert.Contains($"{contentType}, {body.Length} characters", text);
            Assert.DoesNotContain(BodyMarker, text);
        }
    }

    /// <summary>The thrown error (without continueOnError) or everything logged (with it).</summary>
    private static async Task<string> FailureTextAsync(Harness h, bool continueOnError)
    {
        var error = string.Empty;
        if (continueOnError)
        {
            await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);
        }
        else
        {
            error = (await Assert.ThrowsAnyAsync<Exception>(() =>
                h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext))).ToString();
        }

        var logged = string.Join("\n", Fake.GetCalls(h.Logger).SelectMany(call => call.Arguments)
            .SelectMany(argument => argument is object?[] values ? values : [argument])
            .Select(argument => argument?.ToString()));
        return error + "\n" + logged;
    }

    // A JSON body with an "error" object that is no JSON-RPC answer to the request (a gateway's or a wrong
    // endpoint's error envelope) is named by status, type and length, never quoted.
    [Theory]
    [InlineData("initialize", 401, """{"error":{"code":401,"message":"denied for Bearer {token} BODY-MARKER-never-quoted"}}""", "HTTP 401 Unauthorized")]
    [InlineData("tools/call", 502, """{"error":{"code":502,"message":"upstream echo {token} BODY-MARKER-never-quoted"}}""", "HTTP 502 BadGateway")]
    [InlineData("tools/call", 200, """{"error":{"code":-32600,"message":"echo {token} BODY-MARKER-never-quoted"}}""", "no JSON-RPC result")]
    [InlineData("tools/call", 400, """{"jsonrpc":"2.0","error":{"code":-32600,"message":"no id {token} BODY-MARKER-never-quoted"}}""", "HTTP 400 BadRequest")]
    [InlineData("tools/call", 400, """{"jsonrpc":"2.0","id":7,"error":{"code":-32600,"message":"foreign id {token} BODY-MARKER-never-quoted"}}""", "HTTP 400 BadRequest")]
    [InlineData("tools/call", 400, """{"jsonrpc":"1.0","id":2,"error":{"code":-32600,"message":"old version {token} BODY-MARKER-never-quoted"}}""", "HTTP 400 BadRequest")]
    [InlineData("tools/call", 400, """{"jsonrpc":"2.0","id":2,"error":{"code":"E1","message":"text code {token} BODY-MARKER-never-quoted"}}""", "HTTP 400 BadRequest")]
    public async Task AJsonErrorThatIsNoJsonRpcAnswer_IsNeverQuoted(string step, int status, string answer,
        string named)
    {
        var body = answer.Replace("{token}", Token, StringComparison.Ordinal);
        foreach (var continueOnError in new[] { false, true })
        {
            var h = Prepare(Config() with { ContinueOnError = continueOnError }, arguments: PageArgs());
            if (step == "initialize")
            {
                h.Server.InitializeStatus = (HttpStatusCode)status;
                h.Server.InitializeBody = ("application/json", body);
            }
            else
            {
                h.Server.OnToolsCall = _ => Json((HttpStatusCode)status, body);
            }

            var text = await FailureTextAsync(h, continueOnError);
            Assert.Contains(named, text);
            Assert.Contains($"{body.Length} characters", text);
            Assert.DoesNotContain(BodyMarker, text);
            Assert.DoesNotContain(Token, text);
        }
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(500)]
    public async Task AWellFormedJsonRpcError_IsQuotedMaskedAndCut(int status)
    {
        var h = Prepare(Config(), token: LongToken, arguments: PageArgs());
        var longMessage = $"rejected for {LongToken} " + new string('x', 2000);
        h.Server.OnToolsCall = _ => Json((HttpStatusCode)status, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["error"] = new JsonObject { ["code"] = -32603, ["message"] = longMessage }
        }.ToJsonString());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("MCP error -32603 on tool 'knowledge_upsert_page': rejected for ***", ex.Message);
        Assert.DoesNotContain(LongToken[..20], ex.ToString());
        Assert.DoesNotContain(new string('x', McpToolClient.MaxQuotedRpcErrorLength), ex.ToString());
        Assert.Contains("…", ex.Message);
    }

    [Fact]
    public async Task TheServersReasonPhrase_IsNeverQuoted_OnlyTheStandardName()
    {
        foreach (var continueOnError in new[] { false, true })
        {
            var h = Prepare(Config() with { ContinueOnError = continueOnError }, arguments: PageArgs());
            h.Server.OnToolsCall = _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                ReasonPhrase = $"echo {Token} {BodyMarker}",
                Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html")
            };

            var text = await FailureTextAsync(h, continueOnError);
            Assert.Contains("HTTP 502 BadGateway", text);
            Assert.DoesNotContain(BodyMarker, text);
            Assert.DoesNotContain(Token, text);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "NotFound")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable")]
    [InlineData((HttpStatusCode)599, "(non-standard status)")]
    public void StandardReason_NamesTheStatusCode_NotTheServersText(HttpStatusCode status, string expected)
    {
        Assert.Equal(expected, McpToolClient.StandardReason(status));
    }

    [Fact]
    public async Task TheTokenNeverAppearsInTheError_EvenWhenTheServerEchoesIt()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.Forbidden, $"forbidden for Bearer {Token}");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("HTTP 403", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, ex.ToString());
    }

    // A real access token is far longer than the quoted excerpts: the cut must not run through it.
    private static readonly string LongToken = "eyJ" + string.Concat(Enumerable.Repeat("LongTokenPart0123456789", 43));

    [Fact]
    public async Task ALongEchoedToken_InAnHttpErrorBody_NeverReachesTheError()
    {
        var h = Prepare(Config(), token: LongToken, arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.Unauthorized, $"invalid token: {LongToken}");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("HTTP 401", ex.Message);
        Assert.DoesNotContain("invalid token", ex.ToString());
        Assert.DoesNotContain(LongToken[..20], ex.ToString());
    }

    [Fact]
    public async Task ALongEchoedToken_IsMaskedBeforeTheToolErrorIsCut()
    {
        var h = Prepare(Config(), token: LongToken, arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK, ToolResult($"rejected for {LongToken}", isError: true));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext));

        Assert.Contains("rejected for ***", ex.Message);
        Assert.DoesNotContain(LongToken[..20], ex.ToString());
    }

    [Fact]
    public async Task ContinueOnError_LogsTheFailureAndContinues()
    {
        var h = Prepare(Config() with { ContinueOnError = true }, arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","id":2,"error":{"code":-32603,"message":"boom"}}""");

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        VerifyNextCalled(h.Next, h.DataContext, h.NodeContext);
        Assert.Empty(new DataContextWrites(h.DataContext).All);
    }

    // A key the server repeats makes a JsonObject throw, on first access, an ArgumentException that names the key.
    // Such a body is no JSON-RPC message: it is named by status, type and length like any other, and the failure
    // is one continueOnError catches.
    private static readonly string DuplicateKey = "DUPKEY-" + new string('k', 500) + "-" + BodyMarker;

    [Theory]
    [InlineData("error-top", 200, "no JSON-RPC result")]
    [InlineData("error-top", 400, "HTTP 400 BadRequest")]
    [InlineData("error-nested", 500, "HTTP 500 InternalServerError")]
    [InlineData("result-top", 200, "no JSON-RPC result")]
    [InlineData("result-nested", 200, "no JSON-RPC result")]
    [InlineData("sse-error", 200, "no JSON-RPC result")]
    [InlineData("initialize-result", 200, "no JSON-RPC result")]
    public async Task ABodyWithARepeatedKey_IsNoJsonRpcAnswer_AndNeverNamesTheKey(string shape, int status,
        string named)
    {
        var body = shape switch
        {
            "error-top" or "sse-error" =>
                $$$$"""{"jsonrpc":"2.0","id":2,"error":{"code":-32603,"message":"m"},"{{{{DuplicateKey}}}}":1,"{{{{DuplicateKey}}}}":2}""",
            "error-nested" =>
                $$$$"""{"jsonrpc":"2.0","id":2,"error":{"code":-32603,"message":"m","data":{"{{{{DuplicateKey}}}}":1,"{{{{DuplicateKey}}}}":2}}}""",
            "result-top" =>
                $$$$"""{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"ok"}],"{{{{DuplicateKey}}}}":1,"{{{{DuplicateKey}}}}":2}}""",
            "result-nested" or "initialize-result" =>
                $$$$"""{"jsonrpc":"2.0","id":{{{{(shape == "initialize-result" ? 1 : 2)}}}},"result":{"structuredContent":{"{{{{DuplicateKey}}}}":1,"{{{{DuplicateKey}}}}":2}}}""",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        foreach (var continueOnError in new[] { false, true })
        {
            var h = Prepare(Config() with { ContinueOnError = continueOnError }, arguments: PageArgs());
            HttpResponseMessage Answer() => shape == "sse-error"
                ? Sse($"event: message\ndata: {body}\n\n")
                : Json((HttpStatusCode)status, body);
            if (shape == "initialize-result")
            {
                // A success status other than 200 makes the fake server send InitializeBody.
                h.Server.InitializeStatus = (HttpStatusCode)299;
                h.Server.InitializeBody = ("application/json", body);
            }
            else
            {
                h.Server.OnToolsCall = _ => Answer();
            }

            var text = await FailureTextAsync(h, continueOnError);
            Assert.Contains(shape == "initialize-result" ? "for initialize" : named, text);
            Assert.DoesNotContain("DUPKEY", text);
            Assert.DoesNotContain(BodyMarker, text);
            Assert.DoesNotContain(nameof(ArgumentException), text);
            if (continueOnError)
            {
                VerifyNextCalled(h.Next, h.DataContext, h.NodeContext);
                Assert.Empty(new DataContextWrites(h.DataContext).All);
            }
        }
    }

    [Fact]
    public async Task AToolTextWithARepeatedKey_IsWrittenWithTheLastValue()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK, ToolResult("""{"rtId":"first","rtId":"last"}"""));

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        var result = Assert.IsType<JsonObject>(written);
        Assert.Equal("last", result["rtId"]!.GetValue<string>());
        Assert.Single(result);
    }

    [Fact]
    public async Task AContentItemWithATypeOrTextOfAnotherKind_IsSkippedOrEmpty_NeverAnError()
    {
        var h = Prepare(Config(), arguments: PageArgs());
        h.Server.OnToolsCall = _ => Json(HttpStatusCode.OK,
            """{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":7,"text":"skipped"},{"type":"text","text":{"x":1}},{"type":"text","text":"kept"}]}}""");

        await h.Node.ProcessObjectAsync(h.DataContext, h.NodeContext);

        var written = Assert.Single(new DataContextWrites(h.DataContext).All, w => w.Path == "$.result").Value;
        Assert.Equal("\nkept", Assert.IsAssignableFrom<JsonValue>(written).GetValue<string>());
    }

    [Fact]
    public void Redact_ReplacesEveryOccurrenceOfTheToken()
    {
        Assert.Equal("a *** b ***", McpToolCallNode.Redact($"a {Token} b {Token}", Token));
        Assert.Equal("unchanged", McpToolCallNode.Redact("unchanged", null));
    }
}
