using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshAdapter.Sdk.Tests.Helpers;

/// <summary>
///     The exception a run ends with when a Fail@1 node fails it on purpose, as the SDK builds it: only the
///     orchestrator creates one, so a trigger test that needs it runs a one-node Fail@1 pipeline.
/// </summary>
internal static class FailedOnPurposeRuns
{
    public const string FailMessage = "no gap requests sent";

    public static async Task<PipelineFailedOnPurposeException> CreateExceptionAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataPipeline().RegisterEtlContext<IMeshEtlContext>();
        await using var provider = services.BuildServiceProvider();
        var etlContext = A.Fake<IMeshEtlContext>();
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        var failingPipeline = new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration> { new FailNodeConfiguration { Message = FailMessage } }
        };

        return await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(() =>
            provider.GetRequiredService<IEtlDataOrchestrator>().ExecutePipelineAsync(failingPipeline, etlContext));
    }
}
