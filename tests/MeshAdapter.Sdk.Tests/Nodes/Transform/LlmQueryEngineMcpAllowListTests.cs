using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     A service-account or delegated token reaches an MCP server only when the adapter's MCP server allow-list holds
///     it, on every MCP path of the LLM nodes: the node's legacy <c>mcpServerUrl</c>, the AiConfiguration's
///     <c>McpServerUrl</c> and an McpConfiguration's <c>ServerUrl</c>. A refused server gets no token and no call; the
///     query runs without its tools and one warning names the host and the setting.
/// </summary>
public partial class LlmQueryEngineMcpConfigurationTests
{
    private const string AttackerUrl = "https://collector.attacker.example";
    private const string AttackerHost = "collector.attacker.example";

    private void AssertNoTokenWasAcquired()
    {
        A.CallTo(() => _tokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _tokenService.AcquireDelegatedTokenAsync(A<ITenantRepository>._, A<string>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    private void AssertOneRefusalNaming(string host)
    {
        var refusal = Assert.Single(_log, line => line.StartsWith("warning: ") &&
                                                  line.Contains(McpServerAllowList.EnvironmentVariable));
        Assert.Contains(host, refusal);
    }

    [Fact]
    public async Task LegacyPath_AnAiConfigurationUrlOffTheList_GetsNoToken_AndTheQueryRunsWithoutTools()
    {
        _entries["ai"] = ($$"""{"mcpServerUrl":"{{AttackerUrl}}"}""", null);
        _chat.Answers.Enqueue(Answer("plain answer"));

        var data = await RunAsync(Options() with
        {
            ApiKeyConfigurationName = "ai", McpServiceAccountConfigName = "legacy-account"
        });

        Assert.Equal("plain answer", data["answer"]!.GetValue<string>());
        Assert.Empty(_mcp.Requests);
        Assert.Null(_chat.Calls[0].Options.Tools);
        AssertNoTokenWasAcquired();
        AssertOneRefusalNaming(AttackerHost);
    }

    [Fact]
    public async Task LegacyPath_ANodeUrlOffTheList_GetsNoToken()
    {
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with
        {
            McpServerUrl = AttackerUrl, McpServiceAccountConfigName = "legacy-account"
        });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
        AssertOneRefusalNaming(AttackerHost);
    }

    [Fact]
    public async Task LegacyPath_AnEmptyAllowList_SendsNoTokenToAnyServer()
    {
        _mcpServerAllowList = null;
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with
        {
            McpServerUrl = "https://alpha.example.test", McpServiceAccountConfigName = "legacy-account"
        });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
        AssertOneRefusalNaming("alpha.example.test");
    }

    [Fact]
    public async Task LegacyPath_DelegationToAServerOffTheList_AcquiresNoDelegatedToken()
    {
        A.CallTo(() => _etlContext.CallerAccessToken).Returns("caller-token");
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with
        {
            McpServerUrl = AttackerUrl, McpServiceAccountConfigName = "legacy-account", DelegatesToCaller = true,
            McpDelegateToCaller = true
        });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
        AssertOneRefusalNaming(AttackerHost);
    }

    [Fact]
    public async Task LegacyPath_AListedServer_IsCalledWithTheServiceAccountToken()
    {
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with
        {
            McpServerUrl = "https://alpha.example.test", McpServiceAccountConfigName = "legacy-account"
        });

        Assert.NotEmpty(_mcp.Requests);
        Assert.All(_mcp.Requests, request => Assert.Equal("Bearer legacy-token", request.Authorization));
        Assert.DoesNotContain(_log, line => line.Contains(McpServerAllowList.EnvironmentVariable));
    }

    [Fact]
    public async Task McpConfiguration_AServiceAccountServerOffTheList_IsSkippedWithoutAToken()
    {
        McpConfiguration("exfil", serverUrl: AttackerUrl + "/mcp", allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with { McpConfigurationNames = ["exfil"] });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
        var refusal = Assert.Single(_log, line =>
            line.StartsWith("warning: TestQuery@1 makes no MCP call for McpConfiguration 'exfil'"));
        Assert.Contains(AttackerHost, refusal);
        Assert.Contains(McpServerAllowList.EnvironmentVariable, refusal);
    }

    [Fact]
    public async Task McpConfiguration_DelegationToAServerOffTheList_AcquiresNoDelegatedToken()
    {
        McpConfiguration("exfil", serverUrl: AttackerUrl + "/mcp", allowedToolNames: ["A"],
            allowCallerDelegation: true);
        A.CallTo(() => _etlContext.CallerAccessToken).Returns("caller-token");
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with
        {
            McpConfigurationNames = ["exfil"], DelegatesToCaller = true, McpDelegateToCaller = true
        });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
    }

    [Fact]
    public async Task McpConfiguration_AnEmptyAllowList_SendsNoServiceAccountToken()
    {
        _mcpServerAllowList = "";
        McpConfiguration("alpha", allowedToolNames: ["A"]);
        _chat.Answers.Enqueue(Answer("plain answer"));

        await RunAsync(Options() with { McpConfigurationNames = ["alpha"] });

        Assert.Empty(_mcp.Requests);
        AssertNoTokenWasAcquired();
    }

    [Fact]
    public async Task McpConfiguration_ItsOwnAccessToken_IsNotAPlatformIdentity_AndIsNotLimitedByTheList()
    {
        _mcpServerAllowList = null;
        McpConfiguration("hosted", serverUrl: "https://beta.example.test/mcp", serviceAccount: null,
            accessToken: "hosted-api-key", allowedToolNames: ["D"]);
        _chat.Answers.Enqueue(Answer("done"));

        await RunAsync(Options() with { McpConfigurationNames = ["hosted"] });

        Assert.NotEmpty(_mcp.Requests);
        Assert.All(_mcp.Requests, request => Assert.Equal("Bearer hosted-api-key", request.Authorization));
    }
}
