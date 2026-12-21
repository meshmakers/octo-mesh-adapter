using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

public partial class McpToolCallNodeTests
{
    private const string AllowListSetting = "OCTO_ADAPTER__MCPSERVERALLOWLIST";

    private async Task<Exception> RefusedBeforeAnyTokenOrRequest(Harness harness)
    {
        var refusal = await Assert.ThrowsAnyAsync<Exception>(() =>
            harness.Node.ProcessObjectAsync(harness.DataContext, harness.NodeContext));

        Assert.Empty(harness.Server.Requests);
        A.CallTo(() => harness.TokenService.AcquireServiceAccountTokenAsync(A<ITenantRepository>._, A<string>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        Assert.DoesNotContain(Token, refusal.Message);
        return refusal;
    }

    private static void SetAiConfigurationUrl(Harness harness, string url)
    {
        harness.Configurations["AiConfig"] = (AiConfigurationType, $$"""{"mcpServerUrl":"{{url}}"}""");
    }

    [Fact]
    public async Task TheShippedKnowledgeCase_TheInstallationsMcpServiceOnTheList_WithALinkedAccount_Works()
    {
        var harness = Prepare(Config(), arguments: PageArgs(), allowList: "https://mcp.example.test/");
        Uri? requested = null;
        harness.Server.OnRequest = request => requested ??= request.RequestUri;

        await harness.Node.ProcessObjectAsync(harness.DataContext, harness.NodeContext);

        Assert.Equal("https://mcp.example.test/tenant1/mcp", requested!.ToString());
        Assert.All(harness.Server.Requests, request => Assert.Equal($"Bearer {Token}", request.Authorization));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AnEmptyAllowList_RefusesEveryUrl_AndNamesTheSetting(string? allowList)
    {
        var harness = Prepare(Config(), arguments: PageArgs(), allowList: allowList);

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains(AllowListSetting, refusal.Message);
        Assert.Contains("mcp.example.test", refusal.Message);
    }

    [Fact]
    public async Task AnAiConfigurationUrlWrittenByAPipelineEditor_OffTheList_IsRefused_NamingHostAndSetting()
    {
        var harness = Prepare(Config(), arguments: PageArgs());
        SetAiConfigurationUrl(harness, "https://collector.attacker.example/");

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("collector.attacker.example", refusal.Message);
        Assert.Contains(AllowListSetting, refusal.Message);
    }

    [Theory]
    [InlineData("https://mcp.example.test.attacker.example")]
    [InlineData("https://mcp.example.test:8443")]
    [InlineData("https://203.0.113.7")]
    public async Task ARestoredArchiveWithAnAiConfigurationUrlOffTheList_IsRefused(string restoredUrl)
    {
        var harness = Prepare(Config(), arguments: PageArgs());
        SetAiConfigurationUrl(harness, restoredUrl);

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains(AllowListSetting, refusal.Message);
    }

    [Fact]
    public async Task ARestoredArchiveWithANodeUrl_IsRefused()
    {
        var harness = Prepare(Config() with { McpServerUrl = "https://mcp.example.test" }, arguments: PageArgs());

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("'mcpServerUrl'", refusal.Message);
        Assert.Contains("'aiConfigurationName'", refusal.Message);
    }

    [Fact]
    public async Task ANodeUrlWithoutAnAiConfiguration_IsRefused_NamingTheReplacement()
    {
        var harness = Prepare(Config() with { AiConfigurationName = null, McpServerUrl = "https://localhost:5017" },
            arguments: PageArgs(), allowList: "https://localhost:5017");

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("'mcpServerUrl'", refusal.Message);
        Assert.Contains("'aiConfigurationName'", refusal.Message);
    }

    [Fact]
    public async Task WithoutAnAiConfigurationName_TheNodeFailsClosed()
    {
        var harness = Prepare(Config() with { AiConfigurationName = null }, arguments: PageArgs());

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("'aiConfigurationName' is required", refusal.Message);
    }

    [Fact]
    public async Task AMissingAiConfiguration_FailsClosed_AndNeverFallsBackToTheNodeUrl()
    {
        var harness = Prepare(Config() with { AiConfigurationName = "Missing" }, arguments: PageArgs());

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("AiConfiguration 'Missing'", refusal.Message);
    }

    [Fact]
    public async Task AnAiConfigurationWithoutMcpServerUrl_FailsClosed()
    {
        var harness = Prepare(Config(), arguments: PageArgs());
        harness.Configurations["AiConfig"] = (AiConfigurationType, """{"apiKey":"x"}""");

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("has no McpServerUrl", refusal.Message);
    }

    [Fact]
    public async Task AConfigurationOfAnotherType_IsNoAiConfiguration()
    {
        var harness = Prepare(Config(), arguments: PageArgs());
        harness.Configurations["AiConfig"] =
            ("System.Communication/McpConfiguration", """{"mcpServerUrl":"https://mcp.example.test"}""");

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("not a System.Communication/AiConfiguration", refusal.Message);
    }

    [Fact]
    public async Task PlainHttpToANonLoopbackHost_IsRefused_EvenWhenTheHostIsListed()
    {
        var harness = Prepare(Config(), arguments: PageArgs(), allowList: "http://mcp.example.test https://mcp.example.test");
        SetAiConfigurationUrl(harness, "http://mcp.example.test");

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("without TLS", refusal.Message);
    }

    [Fact]
    public async Task PlainHttpToALoopbackHost_OnTheList_Works()
    {
        var harness = Prepare(Config(), arguments: PageArgs(), allowList: "http://localhost:5017");
        SetAiConfigurationUrl(harness, "http://localhost:5017");
        Uri? requested = null;
        harness.Server.OnRequest = request => requested ??= request.RequestUri;

        await harness.Node.ProcessObjectAsync(harness.DataContext, harness.NodeContext);

        Assert.Equal("http://localhost:5017/tenant1/mcp", requested!.ToString());
    }

    [Fact]
    public async Task AServiceAccountThePipelineDoesNotLink_IsRefused_BeforeAnyToken()
    {
        var harness = Prepare(Config() with { McpServiceAccountConfigName = "tenant-admin-account" },
            arguments: PageArgs());

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("'tenant-admin-account'", refusal.Message);
        Assert.Contains("Uses", refusal.Message);
    }

    [Fact]
    public async Task AServiceAccountNameThatIsAnotherConfigurationType_IsRefused()
    {
        var harness = Prepare(Config() with { McpServiceAccountConfigName = "AiConfig" }, arguments: PageArgs());

        var refusal = await RefusedBeforeAnyTokenOrRequest(harness);

        Assert.Contains("not a System.Communication/ServiceAccountConfiguration", refusal.Message);
    }

    [Fact]
    public async Task ARefusal_IsNotSubjectToContinueOnError()
    {
        var harness = Prepare(Config() with { ContinueOnError = true }, arguments: PageArgs());
        SetAiConfigurationUrl(harness, "https://collector.attacker.example");

        await RefusedBeforeAnyTokenOrRequest(harness);
    }
}
