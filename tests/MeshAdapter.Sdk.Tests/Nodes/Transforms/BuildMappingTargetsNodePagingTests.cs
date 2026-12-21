using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

namespace MeshAdapter.Sdk.Tests.Nodes.Transforms;

/// <summary>
///     AB#11213 — BuildMappingTargets@1 reads all DataPointMappings in pages of at most MaxTake (no read without
///     take, so no event 41001) and still builds the targets of every mapping, also of one on the last page.
/// </summary>
public class BuildMappingTargetsNodePagingTests : SessionNodeTestBase
{
    private const string MappingType = "System.Communication/DataPointMapping";
    private static readonly RtCkId<CkTypeId> SourceType = new("Loxone/Control");

    [Fact]
    public async Task ReadsMappingsInBoundedPages_AndResolvesTheMappingOnTheLastPage()
    {
        var store = new PagedReadRepository(TenantRepository);
        store.Add(MappingType, PagedReadRepository.Entities(MappingType, 2500));
        var last = PagedReadRepository.Entities(MappingType, 1, firstId: 9000)[0];
        store.Add(MappingType, [last]);

        // Only the last mapping has a source; every other mapping has none and builds no target.
        var source = new RtEntity(SourceType, new OctoObjectId(PagedReadRepository.Id(9001)));
        source.SetAttributeRawValue("Uuid", "uuid-last");
        var assocs = A.Fake<IResultSet<RtAssociation>>();
        A.CallTo(() => assocs.Items).Returns(new List<RtAssociation>
        {
            new()
            {
                OriginRtId = last.RtId, OriginCkTypeId = last.CkTypeId!, TargetRtId = source.RtId,
                TargetCkTypeId = SourceType, AssociationRoleId = new RtCkId<CkAssociationRoleId>("System.Communication/MapsFrom")
            }
        });
        A.CallTo(() => TenantRepository.GetRtAssociationsAsync(A<IOctoSession>._,
                A<RtEntityId>.That.Matches(id => id.RtId.Equals(last.RtId)), A<RtAssociationExtendedQueryOptions>._))
            .Returns(assocs);
        var sources = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => sources.Items).Returns(new List<RtEntity> { source });
        A.CallTo(() => TenantRepository.GetRtEntitiesByIdAsync(A<IOctoSession>._, SourceType,
                A<IReadOnlyList<OctoObjectId>>.That.Matches(ids => ids.Contains(source.RtId)),
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Returns(sources);

        var config = new BuildMappingTargetsNodeConfiguration
        {
            SourceCkTypeId = SourceType.ToString(),
            SourceIdentifierAttribute = "Uuid",
            TargetPath = "$.targets"
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        object? written = null;
        A.CallTo(dataContext)
            .Where(call => call.Method.Name == nameof(IDataContext.Set) && call.Arguments.Count >= 2 &&
                           (call.Arguments[0] as string) == "$.targets")
            .Invokes(call => written = call.Arguments[1]);

        await new BuildMappingTargetsNode(next, EtlContext, PagedReadRepository.Paging())
            .ProcessObjectAsync(dataContext, nodeContext);

        Assert.True(store.EveryReadBounded);
        Assert.Equal(3, store.TypeReads.Count);
        // Every one of the 2,501 mappings was looked at, the last one built the only target.
        A.CallTo(() => TenantRepository.GetRtAssociationsAsync(A<IOctoSession>._, A<RtEntityId>._,
            A<RtAssociationExtendedQueryOptions>._)).MustHaveHappened(2501, Times.Exactly);
        var target = Assert.Single(Assert.IsAssignableFrom<IEnumerable<BuildMappingTargetsNode.MappingTargetRecord>>(written));
        Assert.Equal("uuid-last", target.Attributes.SourceIdentifier);
    }
}
