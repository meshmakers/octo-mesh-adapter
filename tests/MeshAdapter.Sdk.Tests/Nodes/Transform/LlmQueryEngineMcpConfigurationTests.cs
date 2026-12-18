using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.AI;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     The McpConfiguration path of the LLM query engine: the tenant admin's ceiling (server, identity, allowed
///     tools) per configuration, the node's narrowing across several servers, tool name collisions, the refusal of
///     tools outside the effective set, and the unchanged legacy path without McpConfigurations.
/// </summary>
public partial class LlmQueryEngineMcpConfigurationTests
{
    private const string McpType = "System.Communication/McpConfiguration";

    private readonly IMeshEtlContext _etlContext = A.Fake<IMeshEtlContext>();
    private readonly IGlobalConfiguration _configuration = A.Fake<IGlobalConfiguration>();
    private readonly IServiceAccountTokenService _tokenService = A.Fake<IServiceAccountTokenService>();
    private readonly IHttpClientFactory _httpClientFactory = A.Fake<IHttpClientFactory>();
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly NodeDelegate _next = A.Fake<NodeDelegate>();
    private readonly List<string> _log = [];
    private readonly ScriptedChatClient _chat = new();
    private readonly McpServers _mcp = new();
    private readonly PipelineSecretRegistry _secrets = new();
    private readonly Dictionary<string, (string Json, string? Type)> _entries = new(StringComparer.OrdinalIgnoreCase);

    public LlmQueryEngineMcpConfigurationTests()
    {
        A.CallTo(() => _etlContext.TenantId).Returns("engineTenant");
        A.CallTo(() => _etlContext.TenantRepository).Returns(A.Fake<ITenantRepository>());
        A.CallTo(() => _etlContext.GlobalConfiguration).Returns(_configuration);
        A.CallTo(() => _etlContext.VerifiedPrincipal).Returns(null);
        A.CallTo(() => _httpClientFactory.CreateClient(A<string>._)).ReturnsLazily(() => new HttpClient(_mcp, false));
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, "alpha-account",
            A<CancellationToken>._)).Returns(Task.FromResult<string?>("alpha-token"));
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, "beta-account",
            A<CancellationToken>._)).Returns(Task.FromResult<string?>("beta-token"));
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, "legacy-account",
            A<CancellationToken>._)).Returns(Task.FromResult<string?>("legacy-token"));

        A.CallTo(() => _configuration.IsDefined(A<string>._)).ReturnsLazily((string name) => _entries.ContainsKey(name));
        A.CallTo(() => _configuration.GetRawJson(A<string>._)).ReturnsLazily((string name) => _entries[name].Json);
        A.CallTo(() => _configuration.GetConfigurationTypeId(A<string>._))
            .ReturnsLazily((string name) => _entries.TryGetValue(name, out var e) && e.Type != null
                ? new RtCkId<CkTypeId>(e.Type)
                : null);

        A.CallTo(() => _nodeContext.SecretRegistry).Returns(_secrets);
        A.CallTo(() => _nodeContext.RegisterSecret(A<string?>._))
            .Invokes((string? secret) => _secrets.Register(secret));
        A.CallTo(() => _nodeContext.Debug(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("debug: " + _secrets.Redact(message)));
        A.CallTo(() => _nodeContext.Info(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("info: " + _secrets.Redact(message)));
        A.CallTo(() => _nodeContext.Warning(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("warning: " + _secrets.Redact(message)));
        A.CallTo(() => _nodeContext.Error(A<string>._, A<object[]>._))
            .Invokes((string message, object[] _) => _log.Add("error: " + _secrets.Redact(message)));

        // Two MCP servers; both offer "search".
        _mcp.Tools["alpha.example.test"] = ["A", "B", "C", "search"];
        _mcp.Tools["beta.example.test"] = ["D", "search"];
    }

    private string? _mcpServerAllowList = "https://alpha.example.test, https://beta.example.test";

    private LlmQueryEngine Engine() => new(_etlContext, _httpClientFactory, _tokenService, _ => _chat,
        McpServerAllowList.Parse(_mcpServerAllowList));

    private void McpConfiguration(string name, string? serverUrl = "https://alpha.example.test",
        string? serviceAccount = "alpha-account", bool allowCallerDelegation = false, bool allowAllTools = false,
        string[]? allowedToolNames = null, string? type = McpType, string? accessToken = null)
    {
        var json = new JsonObject
        {
            ["serverUrl"] = serverUrl,
            ["serviceAccountConfigurationName"] = serviceAccount,
            ["accessToken"] = accessToken,
            ["allowCallerDelegation"] = allowCallerDelegation,
            ["allowAllTools"] = allowAllTools,
            ["allowedToolNames"] = new JsonArray((allowedToolNames ?? []).Select(n => (JsonNode)n).ToArray())
        };
        _entries[name] = (json.ToJsonString(), type);
    }

    private static LlmQueryOptions Options() => new()
    {
        NodeDisplayName = "TestQuery@1",
        McpClientName = "OctoMesh-TestQuery",
        DefaultSystemPrompt = "You are a test.",
        ApiKey = "inline-key",
        Model = "any-model",
        MaxTokens = 500,
        Question = "What is it?",
        Path = "$.text",
        TargetPath = "$.answer",
        ResponseFormat = "text",
        MaxToolRounds = 3
    };

    private async Task<JsonNode> RunAsync(LlmQueryOptions options)
    {
        using var document = JsonDocument.Parse("""{"text":"the content"}""");
        using var dataContext = new DataContextImpl(document.RootElement);
        await Engine().RunAsync(options, dataContext, _nodeContext, _next);
        return dataContext.Get<JsonNode>("$")!;
    }

    private IEnumerable<string> OfferedTools() =>
        (_chat.Calls[0].Options.Tools ?? []).Select(t => t.Name).Order(StringComparer.Ordinal);

    private static ChatResponse Answer(string text) =>
        new(new ChatMessage(ChatRole.Assistant, text)) { FinishReason = ChatFinishReason.Stop };

    private static ChatResponse ToolCall(string callId, string name) =>
        new(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(callId, name, new Dictionary<string, object?>())]))
        {
            FinishReason = ChatFinishReason.ToolCalls
        };

    [Fact]
    public async Task TheCeilingHolds_OnlyToolsInCeilingAndNodeListAreOffered_AndAnyOtherCallIsRefusedWithoutReachingTheServer()
    {
        McpConfiguration("alpha", allowedToolNames: ["A", "B"]);
        _chat.Answers.Enqueue(ToolCall("call-1", "C"));
        _chat.Answers.Enqueue(Answer("sorry"));

        var data = await RunAsync(Options() with { McpConfigurationNames = ["alpha"], McpToolNames = ["B", "C"] });

        Assert.Equal("sorry", data["answer"]!.GetValue<string>());
        Assert.Equal(["B"], OfferedTools());
        Assert.DoesNotContain(_mcp.Requests, r => r.Method == "tools/call");
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(_chat.Calls[1].Messages[2].Contents));
        Assert.Equal("Error: the tool 'C' is not available.", result.Result);
        Assert.Contains(_log, line => line.StartsWith("warning: The model asked for the tool 'C'"));
    }

    [Fact]
    public async Task ANodeWithoutToolNames_IsOfferedExactlyTheCeiling()
    {
        McpConfiguration("alpha", allowedToolNames: ["A", "B"]);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Equal(["A", "B"], OfferedTools());
    }

    [Fact]
    public async Task AllowAllTools_OffersEveryToolOfTheServer_IgnoresTheStoredList_AndTheNodeStillNarrows()
    {
        // The list stays stored while the form hides it; with AllowAllTools on it is ignored.
        McpConfiguration("alpha", allowAllTools: true, allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(Answer("ok"));
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });
        Assert.Equal(["A", "B", "C", "search"], OfferedTools());

        _chat.Calls.Clear();
        await RunAsync(Options() with { McpConfigurationNames = ["alpha"], McpToolNames = ["c"] });
        Assert.Equal(["C"], OfferedTools());
    }

    [Fact]
    public async Task AnEmptyCeiling_MeansNoTools_AndNoMcpCallAtAll()
    {
        McpConfiguration("alpha");
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Empty(_mcp.Requests);
        Assert.Null(_chat.Calls[0].Options.Tools);
        Assert.Single(_log, line => line.StartsWith("warning: TestQuery@1 makes no MCP call for McpConfiguration 'alpha'") &&
                                    line.Contains("allows no tools"));
        // The model is told it has no tools.
        Assert.NotEqual("You are a test.", _chat.Calls[0].Options.Instructions);
    }

    [Fact]
    public async Task TheCalls_AuthenticateWithTheServiceAccountOfTheConfiguration_AndNoTokenIsLogged()
    {
        McpConfiguration("alpha", allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(ToolCall("call-1", "A"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with
        {
            McpConfigurationNames = ["alpha"], McpServiceAccountConfigName = null
        });

        Assert.All(_mcp.Requests, r => Assert.Equal("Bearer alpha-token", r.Authorization));
        Assert.Contains(_mcp.Requests, r => r.Method == "tools/call" && r.Host == "alpha.example.test");
        Assert.DoesNotContain(_log, line => line.Contains("alpha-token"));
    }

    [Fact]
    public async Task CallerDelegation_IsRefusedWithoutAnMcpCall_WhenTheConfigurationDoesNotAllowIt()
    {
        McpConfiguration("alpha", allowedToolNames: ["A"], allowCallerDelegation: false);
        A.CallTo(() => _etlContext.CallerAccessToken).Returns("caller-token");
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with
        {
            McpConfigurationNames = ["alpha"], DelegatesToCaller = true, McpDelegateToCaller = true
        });

        Assert.Empty(_mcp.Requests);
        A.CallTo(() => _tokenService.AcquireDelegatedTokenAsync(A<ITenantRepository>._, A<string>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        Assert.Contains(_log, line => line.Contains("McpConfiguration 'alpha'") &&
                                      line.Contains("AllowCallerDelegation is false"));
        Assert.DoesNotContain(_log, line => line.Contains("caller-token"));
    }

    [Fact]
    public async Task CallerDelegation_RunsOnTheDelegatedToken_WhenTheConfigurationAllowsIt()
    {
        McpConfiguration("alpha", allowedToolNames: ["A"], allowCallerDelegation: true);
        A.CallTo(() => _etlContext.CallerAccessToken).Returns("caller-token");
        A.CallTo(() => _tokenService.AcquireDelegatedTokenAsync(A<ITenantRepository>._, "alpha-account",
            "caller-token", A<CancellationToken>._)).Returns(Task.FromResult<string?>("delegated-token"));
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with
        {
            McpConfigurationNames = ["alpha"], DelegatesToCaller = true, McpDelegateToCaller = true
        });

        Assert.NotEmpty(_mcp.Requests);
        Assert.All(_mcp.Requests, r => Assert.Equal("Bearer delegated-token", r.Authorization));
        Assert.Equal(["A"], OfferedTools());
    }

    [Fact]
    public async Task SeveralServers_AreUsedAtOnce_CollidingNamesArePrefixed_AndEachCallReachesItsOwnServer()
    {
        McpConfiguration("alpha", allowAllTools: true);
        McpConfiguration("beta", serverUrl: "https://beta.example.test", serviceAccount: "beta-account",
            allowAllTools: true);
        _chat.Answers.Enqueue(ToolCall("call-1", "beta__search"));
        _chat.Answers.Enqueue(ToolCall("call-2", "D"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha", "beta"] });

        Assert.Equal(["A", "B", "C", "D", "alpha__search", "beta__search"], OfferedTools());
        var calls = _mcp.Requests.Where(r => r.Method == "tools/call").ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(("beta.example.test", "search", "Bearer beta-token"),
            (calls[0].Host, calls[0].ToolName, calls[0].Authorization));
        Assert.Equal(("beta.example.test", "D", "Bearer beta-token"),
            (calls[1].Host, calls[1].ToolName, calls[1].Authorization));
    }

    [Fact]
    public async Task TheNodeList_NarrowsAcrossAllServers_ByTheToolNamesOnTheServers()
    {
        McpConfiguration("alpha", allowAllTools: true);
        McpConfiguration("beta", serverUrl: "https://beta.example.test", serviceAccount: "beta-account",
            allowedToolNames: ["search"]);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha", "beta"], McpToolNames = ["A", "D", "search"] });

        // D is not in beta's ceiling; search on both servers collides.
        Assert.Equal(["A", "alpha__search", "beta__search"], OfferedTools());
    }

    [Theory]
    [InlineData("System.Communication/AiConfiguration")]
    [InlineData(null)]
    public async Task AConfigurationOfAnotherOrUnknownType_IsNoCeiling_AndGetsNoMcpCall(string? type)
    {
        McpConfiguration("alpha", allowAllTools: true, type: type);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Empty(_mcp.Requests);
        Assert.Contains(_log, line => line.StartsWith("warning: TestQuery@1 makes no MCP call for McpConfiguration 'alpha'"));
    }

    [Fact]
    public async Task AnUnknownConfigurationName_FailsTheRun_BeforeAnyMcpOrModelCall_NamingIt()
    {
        McpConfiguration("alpha", allowAllTools: true);
        _chat.Answers.Enqueue(Answer("ok"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Options() with { McpConfigurationNames = ["alpha", "missing"] }));

        Assert.Contains("McpConfiguration 'missing' is not available to this pipeline", ex.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("'Uses'", ex.ToString(), StringComparison.Ordinal);
        Assert.Empty(_mcp.Requests);
        Assert.Empty(_chat.Calls);
    }

    [Fact]
    public async Task AnUnknownConfigurationName_WithContinueOnError_IsLoggedAsError_AndNothingIsCalled()
    {
        _chat.Answers.Enqueue(Answer("ok"));

        var data = await RunAsync(Options() with { McpConfigurationNames = ["missing"], ContinueOnError = true });

        Assert.Contains(_log, line => line.StartsWith("error: Error during AI query: McpConfiguration 'missing' is not available"));
        Assert.Empty(_mcp.Requests);
        Assert.Empty(_chat.Calls);
        Assert.Null(data["answer"]);
        A.CallTo(() => _next(A<IDataContext>._, A<INodeContext>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(404, "text/html", "<html>not here SECRET-BODY</html>", "answered HTTP 404; no tools loaded")]
    [InlineData(200, "text/html", "<html>a login page SECRET-BODY</html>", "answered HTTP 200, but not a JSON-RPC response")]
    [InlineData(200, "application/json", "{\"jsonrpc\":\"2.0\",\"id\":2,\"error\":{\"code\":-32601,\"message\":\"SECRET-BODY\"}}", "answered a JSON-RPC error (code -32601)")]
    [InlineData(200, "application/json", "{\"broken\": SECRET-BODY", "answered HTTP 200, but not a JSON-RPC response")]
    public async Task AToolListThatIsNotMcp_IsNamedInOneWarning_WithoutBodyOrHeaders(int status, string contentType,
        string body, string reason)
    {
        McpConfiguration("alpha", allowAllTools: true);
        _mcp.ToolsListAnswer = (status, contentType, body);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Single(_log, line => line.StartsWith("warning: MCP tools/list at alpha.example.test ") &&
                                    line.Contains(reason));
        Assert.DoesNotContain(_log, line => line.Contains("SECRET-BODY"));
        Assert.DoesNotContain(_log, line => line.Contains("alpha-token"));
        Assert.Null(_chat.Calls[0].Options.Tools);
    }

    [Theory]
    [InlineData(401, "application/json", "{\"error\":\"invalid_token\",\"detail\":\"SECRET-BODY\"}")]
    [InlineData(404, "text/html", "<html>not here SECRET-BODY</html>")]
    public async Task ARefusedInitialize_IsNamedByHostAndStatus_WithoutBodyOrHeaders(int status, string contentType,
        string body)
    {
        McpConfiguration("alpha", allowAllTools: true);
        _mcp.InitializeAnswer = (status, contentType, body);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Single(_log, line => line.StartsWith(
            $"warning: MCP initialize failed: alpha.example.test answered HTTP {status}. "));
        Assert.DoesNotContain(_log, line => line.Contains("SECRET-BODY"));
        Assert.DoesNotContain(_log, line => line.Contains("alpha-token"));
    }

    [Fact]
    public async Task WithBothSet_TheMcpConfigurationsWin_AndTheLegacySettingsAreIgnoredWithAWarning()
    {
        McpConfiguration("alpha", allowedToolNames: ["A"]);
        _entries["ai"] = ("""{"mcpServerUrl":"https://beta.example.test"}""", null);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with
        {
            McpConfigurationNames = ["alpha"],
            ApiKeyConfigurationName = "ai",
            McpServerUrl = "https://beta.example.test",
            McpServiceAccountConfigName = "legacy-account"
        });

        // Without a request the host check below would hold for a run that never reached any MCP server.
        Assert.Contains(_mcp.Requests, r => r.Method == "tools/list");
        Assert.All(_mcp.Requests, r => Assert.Equal("alpha.example.test", r.Host));
        Assert.Contains(_log, line => line.StartsWith("warning: TestQuery@1 uses mcpConfigurationNames") &&
                                      line.Contains("ignored"));
    }

    [Fact]
    public async Task WithoutMcpConfigurations_TheLegacyPathIsUnchanged_AiConfigurationUrlNodeIdentityAndNodeFilter()
    {
        // The AiConfiguration's URL wins over the node's, the node's service account authenticates, mcpToolNames
        // filters the server's tools; no warning about McpConfigurations.
        _entries["ai"] = ("""{"mcpServerUrl":"https://alpha.example.test"}""", null);
        _chat.Answers.Enqueue(ToolCall("call-1", "B"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with
        {
            ApiKeyConfigurationName = "ai",
            McpServerUrl = "https://beta.example.test",
            McpServiceAccountConfigName = "legacy-account",
            McpToolNames = ["b", "search"]
        });

        Assert.Equal(["B", "search"], OfferedTools());
        Assert.All(_mcp.Requests, r => Assert.Equal(("alpha.example.test", "Bearer legacy-token"), (r.Host, r.Authorization)));
        // The legacy URL is a base URL: the tenant id and /mcp are appended, as before.
        Assert.All(_mcp.Requests, r => Assert.Equal("/engineTenant/mcp", r.Path));
        Assert.Contains(_mcp.Requests, r => r.Method == "tools/call" && r.ToolName == "B");
        Assert.Contains("info: Loaded 2 MCP tools from OctoMesh", _log);
        Assert.DoesNotContain(_log, line => line.Contains("McpConfiguration"));
    }

    [Fact]
    public async Task TheServerUrl_IsTheFullEndpoint_AndIsUsedAsIs()
    {
        McpConfiguration("alpha", serverUrl: "https://alpha.example.test/some/path/mcp", allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(ToolCall("call-1", "A"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Equal(["initialize", "tools/list", "tools/call"], _mcp.Requests.Select(r => r.Method));
        Assert.All(_mcp.Requests, r => Assert.Equal("/some/path/mcp", r.Path));
    }

    [Fact]
    public async Task WithoutServiceAccountAndAccessToken_TheServerIsCalledWithoutAnAuthorizationHeader()
    {
        McpConfiguration("public", serverUrl: "https://alpha.example.test/mcp", serviceAccount: null,
            allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(ToolCall("call-1", "A"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with { McpConfigurationNames = ["public"] });

        Assert.Contains(_mcp.Requests, r => r.Method == "tools/call" && r.ToolName == "A");
        Assert.All(_mcp.Requests, r => Assert.Null(r.Authorization));
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task TheAccessToken_IsSentAsBearer_AndNeverLogged()
    {
        const string token = "mcp-api-key-1234567890";
        McpConfiguration("hosted", serverUrl: "https://beta.example.test/mcp", serviceAccount: null,
            accessToken: token, allowedToolNames: ["D"]);
        // The server echoes the token in its answer; the debug line of the answer must mask it.
        _mcp.Tools["beta.example.test"] = ["D", token];
        _chat.Answers.Enqueue(ToolCall("call-1", "D"));
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with { McpConfigurationNames = ["hosted"] });

        Assert.Contains(_mcp.Requests, r => r.Method == "tools/call" && r.ToolName == "D");
        Assert.All(_mcp.Requests, r => Assert.Equal("Bearer " + token, r.Authorization));
        Assert.DoesNotContain(_log, line => line.Contains(token));
    }

    [Fact]
    public async Task ServiceAccountAndAccessTokenTogether_FailTheRun_BeforeAnyMcpCall_WithoutNamingTheToken()
    {
        const string token = "mcp-api-key-both-set";
        McpConfiguration("both", accessToken: token, allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(Answer("never"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Options() with
        {
            McpConfigurationNames = ["both"]
        }));

        Assert.Contains("sets both ServiceAccountConfigurationName and AccessToken", ex.ToString());
        Assert.DoesNotContain(token, ex.ToString());
        Assert.Empty(_mcp.Requests);
        Assert.DoesNotContain(_log, line => line.Contains(token));
    }

    [Fact]
    public void TheSettings_PrintWithoutTheAccessToken()
    {
        var settings = new McpConfigurationSettings("hosted", "https://mcp.example.test/mcp", null, "secret-value",
            false, false, ["A"]);

        Assert.DoesNotContain("secret-value", settings.ToString());
        Assert.Contains("HasAccessToken = True", settings.ToString());
    }

    [Fact]
    public void APrefixedName_KeepsOnlyLettersDigitsUnderscoreAndDash_OfTheConfigurationName()
    {
        Assert.Equal("my_mcp_server-1__search", McpToolSet.BuildPrefixedName("my.mcp server-1", "search"));
    }

    [Fact]
    public async Task APrefixedNameOverTheProviderLimit_IsLeftOutWithAWarning()
    {
        var longName = new string('x', 70);
        McpConfiguration(longName, allowAllTools: true);
        McpConfiguration("beta", serverUrl: "https://beta.example.test", serviceAccount: "beta-account",
            allowAllTools: true);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = [longName, "beta"] });

        Assert.Equal(["A", "B", "C", "D", "beta__search"], OfferedTools());
        Assert.Contains(_log, line => line.Contains("longer than 64 characters"));
    }

    [Fact]
    public async Task APlainNameThatAnotherServersPrefixedToolHas_IsLeftOutWithAWarning()
    {
        // Both offer "search", so alpha's becomes "alpha__search"; beta also lists a tool of that very name.
        _mcp.Tools["beta.example.test"] = ["search", "alpha__search"];
        McpConfiguration("alpha", allowAllTools: true);
        McpConfiguration("beta", serverUrl: "https://beta.example.test", serviceAccount: "beta-account",
            allowAllTools: true);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha", "beta"] });

        Assert.Equal(["A", "B", "C", "alpha__search", "beta__search"], OfferedTools());
        Assert.Single(_log, line => line.StartsWith(
            "warning: MCP tool 'alpha__search' of McpConfiguration 'beta' has the name another server's tool",
            StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://mcp.example.test/mcp", "alpha-account", null)]
    [InlineData("http://mcp.example.test/mcp", null, "mcp-api-key-plain-http")]
    [InlineData("http://mcp.example.test/mcp", null, null)]
    [InlineData("https://user:pass@mcp.example.test/mcp", null, null)]
    [InlineData("mcp-api-key-pasted-as-url", null, null)]
    public async Task AServerUrlThatBreaksTheHttpsRule_FailsTheRun_BeforeAnyCall_NamingTheRuleNotTheValue(
        string serverUrl, string? serviceAccount, string? accessToken)
    {
        McpConfiguration("plain", serverUrl: serverUrl, serviceAccount: serviceAccount, accessToken: accessToken,
            allowAllTools: true);
        _chat.Answers.Enqueue(Answer("never"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Options() with { McpConfigurationNames = ["plain"] }));

        Assert.Contains("The ServerUrl of McpConfiguration 'plain' is not allowed: ", ex.ToString(),
            StringComparison.Ordinal);
        Assert.Contains("No MCP call was made.", ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(serverUrl, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("user:pass", ex.ToString(), StringComparison.Ordinal);
        Assert.Empty(_mcp.Requests);
        Assert.Empty(_chat.Calls);
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        if (accessToken != null)
        {
            Assert.DoesNotContain(_log, line => line.Contains(accessToken, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task APlainHttpServerUrl_IsRefusedWithTheTlsRule_AndALoopbackHttpServerUrl_IsCalled()
    {
        McpConfiguration("plain", serverUrl: "http://mcp.example.test/mcp", serviceAccount: null,
            allowAllTools: true);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Options() with { McpConfigurationNames = ["plain"] }));
        Assert.Contains("the MCP calls would leave the adapter without TLS. Use https, or http only on a loopback " +
                        "address", ex.ToString(), StringComparison.Ordinal);

        _mcp.Tools["localhost"] = ["L"];
        McpConfiguration("local", serverUrl: "http://localhost:3000/mcp", serviceAccount: null, allowAllTools: true);
        _chat.Answers.Enqueue(Answer("ok"));

        await RunAsync(Options() with { McpConfigurationNames = ["local"] });

        Assert.Equal(["L"], OfferedTools());
    }

    [Fact]
    public async Task ARefusedSecondConfiguration_FailsTheRun_BeforeTheFirstIsCalledOrGetsAToken()
    {
        McpConfiguration("alpha", allowAllTools: true);
        McpConfiguration("beta", serverUrl: "http://beta.example.test", serviceAccount: "beta-account",
            allowAllTools: true);
        _chat.Answers.Enqueue(Answer("never"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Options() with { McpConfigurationNames = ["alpha", "beta"] }));

        Assert.Contains("The ServerUrl of McpConfiguration 'beta' is not allowed", ex.ToString(),
            StringComparison.Ordinal);
        Assert.Empty(_mcp.Requests);
        Assert.Empty(_chat.Calls);
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ASecondConfigurationWithBothCredentials_FailsTheRun_BeforeTheFirstIsCalledOrGetsAToken()
    {
        const string token = "mcp-api-key-second-both";
        McpConfiguration("alpha", allowAllTools: true);
        McpConfiguration("beta", serverUrl: "https://beta.example.test", serviceAccount: "beta-account",
            accessToken: token, allowAllTools: true);
        _chat.Answers.Enqueue(Answer("never"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunAsync(Options() with { McpConfigurationNames = ["alpha", "beta"] }));

        Assert.Contains("McpConfiguration 'beta' sets both ServiceAccountConfigurationName and AccessToken",
            ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, ex.ToString(), StringComparison.Ordinal);
        Assert.Empty(_mcp.Requests);
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    private sealed record McpRequest(string Host, string Method, string? ToolName, string? Authorization, string Path);

    /// <summary>MCP servers by host, each with its own tool names; every request is recorded.</summary>
    private sealed class McpServers : HttpMessageHandler
    {
        public Dictionary<string, string[]> Tools { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<McpRequest> Requests { get; } = [];

        /// <summary>When set, every tools/list is answered with this status, content type and body.</summary>
        public (int Status, string ContentType, string Body)? ToolsListAnswer { get; set; }

        /// <summary>When set, every initialize is answered with this status, content type and body.</summary>
        public (int Status, string ContentType, string Body)? InitializeAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var method = body["method"]!.GetValue<string>();
            var host = request.RequestUri!.Host;
            Requests.Add(new McpRequest(host, method, body["params"]?["name"]?.GetValue<string>(),
                request.Headers.Authorization?.ToString(), request.RequestUri.AbsolutePath));
            if ((method == "tools/list" ? ToolsListAnswer : method == "initialize" ? InitializeAnswer : null) is
                { } scripted)
            {
                return new HttpResponseMessage((HttpStatusCode)scripted.Status)
                {
                    Content = new StringContent(scripted.Body, Encoding.UTF8, scripted.ContentType)
                };
            }

            var answer = method switch
            {
                "initialize" => """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26"}}""",
                "tools/list" => new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["result"] = new JsonObject
                    {
                        ["tools"] = new JsonArray(Tools[host]
                            .Select(name => (JsonNode)new JsonObject { ["name"] = name, ["description"] = name })
                            .ToArray())
                    }
                }.ToJsonString(),
                _ => """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"ok"}]}}"""
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>A chat client that answers from a script and keeps what it was asked.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        public Queue<ChatResponse> Answers { get; } = new();
        public List<(List<ChatMessage> Messages, ChatOptions Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.ToList(), options!));
            return Task.FromResult(Answers.Dequeue());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
