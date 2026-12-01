using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Configuration;

/// <summary>
///     The mesh adapter registers <c>PostgreSqlWrite@1</c> of the communication SDK: configuration (which puts it into
///     the pipeline schema), node and batch writer.
/// </summary>
public class PostgreSqlNodesRegistrationTests
{
    [Fact]
    public void PostgreSqlWrite_IsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOctoMeshAdapter();
        using var provider = services.BuildServiceProvider();

        var lookup = provider.GetRequiredService<INodeQualifiedNameLookupService>();
        Assert.True(lookup.TryGetConfigurationNodeType(DryRunHonouredLoadNodes.PostgreSqlWrite, out var type));
        Assert.Equal(typeof(PostgreSqlWriteNodeConfiguration), type);

        Assert.True(provider.GetRequiredService<INodeLookupService>()
            .TryGetNodeConfigurationQualifiedName(typeof(PostgreSqlWriteNodeConfiguration), out var name));
        Assert.Equal("PostgreSqlWrite@1", name);
        Assert.NotNull(provider.GetService<IPostgreSqlBatchWriter>());
    }
}
