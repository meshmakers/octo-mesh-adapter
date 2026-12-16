using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

public class McpServerAllowListTests
{
    private static Uri Endpoint(string url) => new(url);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptySetting_AllowsNoEndpoint(string? configuredValue)
    {
        var allowList = McpServerAllowList.Parse(configuredValue);

        Assert.True(allowList.IsEmpty);
        Assert.False(allowList.Allows(Endpoint("https://mcp.example.test/tenant1/mcp")));
    }

    [Fact]
    public void TheInstallationsMcpService_AllowsItsTenantEndpoints()
    {
        var allowList = McpServerAllowList.Parse("https://mcp.example.test");

        Assert.True(allowList.Allows(Endpoint("https://mcp.example.test/tenant1/mcp")));
        Assert.True(allowList.Allows(Endpoint("https://MCP.Example.Test:443/tenant2/mcp")));
    }

    [Theory]
    [InlineData("https://mcp.example.test.attacker.example/tenant1/mcp")]
    [InlineData("https://attacker.example/tenant1/mcp")]
    [InlineData("https://mcp.example.test:8443/tenant1/mcp")]
    [InlineData("http://mcp.example.test/tenant1/mcp")]
    [InlineData("https://example.test/tenant1/mcp")]
    [InlineData("https://mcp.example.test./tenant1/mcp")]
    [InlineData("https://mcp.exämple.test/tenant1/mcp")]
    public void AnotherHostPortOrScheme_IsNotAllowed(string endpoint)
    {
        var allowList = McpServerAllowList.Parse("https://mcp.example.test");

        Assert.False(allowList.Allows(Endpoint(endpoint)));
    }

    [Theory]
    [InlineData("https://gateway.example/mcp-service/tenant1/mcp", true)]
    [InlineData("https://gateway.example/mcp-service/", true)]
    [InlineData("https://gateway.example/mcp-service-other/tenant1/mcp", false)]
    [InlineData("https://gateway.example/other/tenant1/mcp", false)]
    [InlineData("https://gateway.example/tenant1/mcp", false)]
    [InlineData("https://gateway.example/mcp-service/../other/mcp", false)]
    [InlineData("https://gateway.example/mcp-service/%2e%2e/other/mcp", false)]
    [InlineData("https://gateway.example/mcp-service/%2E%2E/other/mcp", false)]
    [InlineData("https://gateway.example/mcp-service/.%2e/other/mcp", false)]
    [InlineData("https://gateway.example/mcp-service%2f..%2fother/mcp", false)]
    [InlineData("https://gateway.example/mcp-service/tenant1%5c..%5cother/mcp", false)]
    public void APathPrefix_MatchesWholeSegmentsOnly(string endpoint, bool expected)
    {
        var allowList = McpServerAllowList.Parse("https://gateway.example/mcp-service/");

        Assert.Equal(expected, allowList.Allows(Endpoint(endpoint)));
    }

    [Fact]
    public void SeveralEntries_AreSeparatedByCommaSemicolonOrWhitespace()
    {
        var allowList = McpServerAllowList.Parse(
            "https://mcp.example.test, https://mcp.other.test;http://localhost:5017\nhttps://third.test");

        Assert.Equal(4, allowList.EntryCount);
        Assert.True(allowList.Allows(Endpoint("https://mcp.other.test/t/mcp")));
        Assert.True(allowList.Allows(Endpoint("http://localhost:5017/t/mcp")));
        Assert.True(allowList.Allows(Endpoint("https://third.test/t/mcp")));
    }

    [Theory]
    [InlineData("http://mcp.example.test")]
    [InlineData("https://user:secret@mcp.example.test")]
    [InlineData("https://mcp.example.test/?x=1")]
    [InlineData("https://mcp.example.test/#part")]
    [InlineData("mcp.example.test")]
    [InlineData("ftp://mcp.example.test")]
    public void AnEntryThatBreaksTheUrlRule_IsIgnored_AndCounted(string entry)
    {
        var allowList = McpServerAllowList.Parse(entry);

        Assert.True(allowList.IsEmpty);
        Assert.Equal(1, allowList.IgnoredEntryCount);
        Assert.False(allowList.Allows(Endpoint("https://mcp.example.test/tenant1/mcp")));
        Assert.False(allowList.Allows(Endpoint("http://mcp.example.test/tenant1/mcp")));
    }

    [Fact]
    public void PlainHttp_IsAllowedOnlyForALoopbackEntry()
    {
        var allowList = McpServerAllowList.Parse("http://localhost:5017 http://127.0.0.1:5017");

        Assert.Equal(2, allowList.EntryCount);
        Assert.True(allowList.Allows(Endpoint("http://localhost:5017/tenant1/mcp")));
        Assert.True(allowList.Allows(Endpoint("http://127.0.0.1:5017/tenant1/mcp")));
    }

    [Fact]
    public void AnIdnEntry_MatchesItsUnicodeAndPunycodeSpelling()
    {
        var allowList = McpServerAllowList.Parse("https://mcp.exämple.test");

        Assert.True(allowList.Allows(Endpoint("https://mcp.exämple.test/tenant1/mcp")));
        Assert.True(allowList.Allows(Endpoint("https://mcp.xn--exmple-cua.test/tenant1/mcp")));
        Assert.False(allowList.Allows(Endpoint("https://mcp.example.test/tenant1/mcp")));
    }

    [Theory]
    [InlineData("https://mcp.example.test/tenant1%2f..%2fother/mcp")]
    [InlineData("https://mcp.example.test/tenant1%5C..%5Cother/mcp")]
    public void AnEncodedSeparator_IsNeverAllowed_EvenUnderARootEntry(string endpoint)
    {
        var allowList = McpServerAllowList.Parse("https://mcp.example.test");

        Assert.False(allowList.Allows(Endpoint(endpoint)));
    }

    [Fact]
    public void AnEndpointWithUserInfo_IsNeverAllowed()
    {
        var allowList = McpServerAllowList.Parse("https://mcp.example.test");

        Assert.False(allowList.Allows(Endpoint("https://user@mcp.example.test/tenant1/mcp")));
    }
}
