using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     The trigger context of the mesh adapter keeps the promises of the <c>concurrency</c> setting (AB#11359).
/// </summary>
public class MeshAdapterTriggerContextRunContractTests : PipelineRunContractTests
{
    private Exception? _nextFailure;

    protected override ITriggerContext CreateTriggerContext(IServiceProvider serviceProvider, string tenantId,
        OctoObjectId dataFlowRtId, RtEntityId pipelineRtEntityId, INodeContext nodeContext,
        IGlobalConfiguration globalConfiguration)
    {
        return new MeshAdapterTriggerContext(serviceProvider, tenantId, dataFlowRtId, pipelineRtEntityId, nodeContext,
            globalConfiguration);
    }

    protected override IContextCreatorService CreateContextCreatorService()
    {
        var service = A.Fake<IContextCreatorService>();
        A.CallTo(() => service.CreateEtlContext<IMeshEtlContext>(A<PipelineRegistration>._,
            A<ExecutePipelineOptions>._, A<Guid>._)).ReturnsLazily(() =>
        {
            if (Interlocked.Exchange(ref _nextFailure, null) is { } failure)
            {
                throw failure;
            }

            var etlContext = A.Fake<IMeshEtlContext>();
            A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
            return Task.FromResult(etlContext);
        });
        return service;
    }

    protected override void FailNextEtlContext(Exception exception)
    {
        _nextFailure = exception;
    }
}
