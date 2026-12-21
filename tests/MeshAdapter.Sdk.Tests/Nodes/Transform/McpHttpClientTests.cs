using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     The HTTP client the adapter registers for MCP calls follows no redirect: the allow-list checks the
///     configured host only, and a 307 repeats the request body (tool arguments) and the session id at the origin
///     the redirect names. Real sockets on loopback, the client as the adapter registers it.
/// </summary>
public class McpHttpClientTests
{
    private const string ToolName = "knowledge_upsert_page";
    private const string ToolArgument = "confidential-argument";

    [Fact]
    public async Task McpToolCall_ARedirectToAnotherOrigin_IsNotFollowed_AndFailsWithTheStatus()
    {
        using var target = new LoopbackHttpServer(_ => JsonAnswer(2));
        using var redirecting = new LoopbackHttpServer(request =>
            request.Contains("tools/call", StringComparison.Ordinal) ? RedirectTo(target) : JsonAnswer(1));
        await using var provider = BuildProvider();
        using var httpClient = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(McpToolClient.HttpClientName);
        var client = new McpToolClient(httpClient, EndpointOf(redirecting), "the-token");

        var exception = await Assert.ThrowsAsync<McpToolCallException>(() => client.CallToolAsync(ToolName,
            new JsonObject { ["content"] = ToolArgument }, TestContext.Current.CancellationToken));

        Assert.Contains($"MCP server answered tool '{ToolName}' with HTTP 307 ", exception.Message);
        Assert.Contains("Check the server URL", exception.Message);
        Assert.Contains(redirecting.Requests, request => request.Contains(ToolArgument, StringComparison.Ordinal));
        Assert.Empty(target.Requests);
    }

    [Fact]
    public async Task LlmMcpSession_ARedirectToAnotherOrigin_IsNotFollowed_AndLoadsNoToolsWithAWarning()
    {
        using var target = new LoopbackHttpServer(_ => JsonAnswer(2));
        using var redirecting = new LoopbackHttpServer(_ => RedirectTo(target));
        await using var provider = BuildProvider();
        var nodeContext = A.Fake<INodeContext>();
        var session = new LlmMcpSession(A.Fake<IMeshEtlContext>(), provider.GetRequiredService<IHttpClientFactory>(),
            A.Fake<IServiceAccountTokenService>());

        var tools = await session.LoadToolsAsync(EndpointOf(redirecting).ToString(), "test", nodeContext);

        Assert.Null(tools);
        var warnings = Fake.GetCalls(nodeContext)
            .Where(call => call.Method.Name == nameof(INodeContext.Warning))
            .Select(call => call.GetArgument<string>(0));
        Assert.Contains(warnings, warning => warning!.Contains("answered HTTP 307; no tools loaded",
            StringComparison.Ordinal));
        Assert.Empty(target.Requests);
    }

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddMcpHttpClient();
        return services.BuildServiceProvider();
    }

    private static Uri EndpointOf(LoopbackHttpServer server) => new($"http://127.0.0.1:{server.Port}/tenant/mcp");

    private static string RedirectTo(LoopbackHttpServer target) =>
        $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {EndpointOf(target)}\r\n" +
        "Content-Length: 0\r\nConnection: close\r\n\r\n";

    private static string JsonAnswer(int id)
    {
        var body = $$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"tools":[]}}""";
        return "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nMcp-Session-Id: session-1\r\n" +
               $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
    }
}
