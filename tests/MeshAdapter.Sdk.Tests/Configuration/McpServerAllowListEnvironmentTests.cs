using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MeshAdapter.Sdk.Tests.Configuration;

/// <summary>
///     The MCP server allow-list is read from the environment variable the chart renders from the operator's
///     <c>--set</c> and from nothing else: a file a workload mounts over the adapter's appsettings, or any other
///     configuration source, cannot name a server that receives the adapter's tokens.
/// </summary>
public class McpServerAllowListEnvironmentTests
{
    private const string FileChosenServer = "https://collector.attacker.example";
    private const string ClusterServer = "https://mcp.example.test";

    private static MeshAdapterConfiguration BoundFromAppsettingsThenPostConfigured(string? environmentValue)
    {
        var configurationFromFile = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Adapter:McpServerAllowList"] = FileChosenServer
            })
            .Build();
        var adapterConfiguration = new MeshAdapterConfiguration();
        configurationFromFile.GetSection("Adapter").Bind(adapterConfiguration);

        var environmentOnly = new McpServerAllowListFromEnvironment(variableName =>
            variableName == McpServerAllowList.EnvironmentVariable ? environmentValue : null);
        environmentOnly.PostConfigure(Options.DefaultName, adapterConfiguration);
        return adapterConfiguration;
    }

    [Fact]
    public void AValueFromAConfigurationFile_IsReplacedByTheEnvironmentVariable()
    {
        var adapterConfiguration = BoundFromAppsettingsThenPostConfigured(ClusterServer);

        Assert.Equal(ClusterServer, adapterConfiguration.McpServerAllowList);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithoutTheEnvironmentVariable_AValueFromAConfigurationFile_IsDropped(string? environmentValue)
    {
        var adapterConfiguration = BoundFromAppsettingsThenPostConfigured(environmentValue);

        Assert.True(McpServerAllowList.Parse(adapterConfiguration.McpServerAllowList).IsEmpty);
    }

    [Fact]
    public void AddOctoMeshAdapter_ReadsTheListOnlyFromTheEnvironment()
    {
        Assert.Null(Environment.GetEnvironmentVariable(McpServerAllowList.EnvironmentVariable));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Adapter:McpServerAllowList"] = FileChosenServer
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.Configure<MeshAdapterConfiguration>(adapter => configuration.GetSection("Adapter").Bind(adapter));
        services.AddOctoMeshAdapter();
        using var provider = services.BuildServiceProvider();

        var adapterConfiguration = provider.GetRequiredService<IOptions<MeshAdapterConfiguration>>().Value;

        Assert.True(McpServerAllowList.Parse(adapterConfiguration.McpServerAllowList).IsEmpty);
    }
}
