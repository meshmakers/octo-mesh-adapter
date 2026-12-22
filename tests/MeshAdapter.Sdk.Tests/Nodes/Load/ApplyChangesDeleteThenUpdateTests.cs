using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;

namespace MeshAdapter.Sdk.Tests.Nodes.Load;

/// <summary>
///     The order of a delete and other changes of one entity in one batch of <c>ApplyChanges@2</c>: a delete followed by
///     an update or a replace refuses the whole batch, every other order keeps its meaning.
/// </summary>
public class ApplyChangesDeleteThenUpdateTests : SessionNodeTestBase
{
    private const string EntityUpdatesPath = "$.entityUpdates";
    private const string First = "000000000000000000000001";
    private const string Second = "000000000000000000000002";
    private static readonly RtCkId<CkTypeId> TestType = new("TestModel/TestType");

    // Document is a collection root with the derived types Invoice and CreditNote; Other has a collection of its own.
    private static readonly RtCkId<CkTypeId> Document = new("Test/Document");
    private static readonly RtCkId<CkTypeId> Invoice = new("Test/Invoice");
    private static readonly RtCkId<CkTypeId> CreditNote = new("Test/CreditNote");
    private static readonly RtCkId<CkTypeId> Other = new("Test/Other");
    private static readonly RtCkId<CkTypeId> Unknown = new("Test/Unknown");

    private IReadOnlyList<IEntityUpdateInfo<RtEntity>>? _written;

    public ApplyChangesDeleteThenUpdateTests()
    {
        A.CallTo(() => TenantRepository.ApplyChangesAsync(A<IOctoSession>._,
                A<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>._, A<IReadOnlyList<AssociationUpdateInfo>>._,
                A<OperationResult>._))
            .Invokes((IOctoSession _, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entities,
                IReadOnlyList<AssociationUpdateInfo> _, OperationResult _) => _written = entities);
    }

    private static RtEntityId Id(string rtId) => new(TestType, new OctoObjectId(rtId));

    private static RtEntity Entity(string rtId, string name = "changed") =>
        new(TestType, new OctoObjectId(rtId), new Dictionary<string, object?> { ["Name"] = name });

    private static EntityUpdateInfo<RtEntity> Delete(string rtId) => EntityUpdateInfo<RtEntity>.CreateDelete(Id(rtId));

    private static EntityUpdateInfo<RtEntity> Update(string rtId) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(Id(rtId), Entity(rtId));

    private static EntityUpdateInfo<RtEntity> Replace(string rtId) =>
        EntityUpdateInfo<RtEntity>.CreateReplace(Id(rtId), Entity(rtId));

    private static EntityUpdateInfo<RtEntity> Insert(string rtId) =>
        EntityUpdateInfo<RtEntity>.CreateInsert(Entity(rtId, "recreated"));

    private static EntityUpdateInfo<RtEntity> ItemUpdate(string rtId) =>
        EntityUpdateInfo<RtEntity>.CreateRecordArrayItemUpdate(Id(rtId), new RtEntity(TestType, new OctoObjectId(rtId)),
            [new RtRecordArrayItemUpdate("States", "ExternalId", "a", new Dictionary<string, object?> { ["Value"] = 1 })]);

    private static EntityUpdateInfo<RtEntity> SecretClear(string rtId) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(Id(rtId), new RtEntity(TestType, new OctoObjectId(rtId)),
            new List<string> { "ApiKey" });

    private static EntityUpdateInfo<RtEntity> Delete(RtCkId<CkTypeId> type) =>
        EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(type, new OctoObjectId(First)));

    private static EntityUpdateInfo<RtEntity> Update(RtCkId<CkTypeId> type) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(type, new OctoObjectId(First)),
            new RtEntity(type, new OctoObjectId(First), new Dictionary<string, object?> { ["Name"] = "changed" }));

    private static EntityUpdateInfo<RtEntity> Insert(RtCkId<CkTypeId> type) =>
        EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(type, new OctoObjectId(First)));

    private static CkId<CkTypeId> Versioned(RtCkId<CkTypeId> type) =>
        new(type.FullName.Replace("Test/", "Test-1.0.0/"));

    private static CkTypeGraph Graph(RtCkId<CkTypeId> type, RtCkId<CkTypeId> collectionRoot) =>
        new(Versioned(type), isAbstract: false, isFinal: false, isCollectionRoot: type.Equals(collectionRoot),
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: Versioned(collectionRoot),
            derivedTypes: [], definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false);

    private static ICkCacheService CacheWithCollections()
    {
        var cache = ReplacedCreateTestSupport.LoadedCacheWithoutReplacedTypes();
        foreach (var (type, root) in new[]
                     { (Document, Document), (Invoice, Document), (CreditNote, Document), (Other, Other) })
        {
            var graph = Graph(type, root);
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => cache.TryGetRtCkType(A<string>._, type, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        return cache;
    }

    private Task RunAsync(IPipelineExecutionMode? mode, params EntityUpdateInfo<RtEntity>[] updates) =>
        RunAsync(ReplacedCreateTestSupport.LoadedCacheWithoutReplacedTypes(), mode, updates);

    private async Task RunAsync(ICkCacheService cache, IPipelineExecutionMode? mode,
        params EntityUpdateInfo<RtEntity>[] updates)
    {
        var (dataContext, nodeContext, next) = PrepareTest(
            new ApplyChangesNodeConfiguration2 { EntityUpdatesPath = EntityUpdatesPath }, executionMode: mode);
        A.CallTo(() => dataContext.Get<List<EntityUpdateInfo<RtEntity>>>(EntityUpdatesPath)).Returns([.. updates]);

        await new ApplyChangesNode2(next, EtlContext, cache)
            .ProcessObjectAsync(dataContext, nodeContext);
    }

    private void AssertNothingWritten()
    {
        Assert.Null(_written);
        A.CallTo(() => Session.StartTransaction()).MustNotHaveHappened();
        A.CallTo(() => Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    private static EntityUpdateInfo<RtEntity> Change(string kind, string rtId) => kind switch
    {
        "update" => Update(rtId),
        "replace" => Replace(rtId),
        "itemUpdate" => ItemUpdate(rtId),
        "secretClear" => SecretClear(rtId),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    [Theory]
    [InlineData("update")]
    [InlineData("replace")]
    [InlineData("itemUpdate")]
    [InlineData("secretClear")]
    public async Task DeleteThenChange_OfOneEntity_FailsWithTheCode_AndWritesNothingOfTheBatch(string kind)
    {
        var refused = await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() =>
            RunAsync(null, Update(Second), Delete(First), Change(kind, First)));

        Assert.Equal("APPLY_CHANGES_DELETE_THEN_UPDATE", refused.Code);
        Assert.Equal([Id(First)], refused.Entities);
        Assert.Contains("APPLY_CHANGES_DELETE_THEN_UPDATE: ", refused.Message);
        Assert.Contains($"TestModel/TestType@{First}", refused.Message);
        Assert.DoesNotContain(Second, refused.Message);
        AssertNothingWritten();
    }

    [Fact]
    public async Task DeleteThenUpdate_InADryRun_FailsToo()
    {
        await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() =>
            RunAsync(new DefaultPipelineExecutionMode { IsDryRun = true }, Delete(First), Update(First)));

        AssertNothingWritten();
    }

    [Fact]
    public async Task UpdateDeleteUpdate_FailsToo()
    {
        await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() =>
            RunAsync(null, Update(First), Delete(First), Update(First)));

        AssertNothingWritten();
    }

    [Fact]
    public async Task EveryContradictedEntity_IsNamedOnce_InTheOrderOfTheBatch()
    {
        var refused = await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() => RunAsync(null,
            Delete(Second), Delete(First), Update(Second), Update(First), Update(Second)));

        Assert.Equal([Id(Second), Id(First)], refused.Entities);
    }

    [Fact]
    public void ALongList_IsCutInTheMessage_AndCompleteInTheException()
    {
        var entities = Enumerable.Range(1, 25).Select(i => Id(i.ToString("x24"))).ToList();

        var refused = new ApplyChangesDeleteThenUpdateException("transformations/0", entities);

        Assert.Equal(25, refused.Entities.Count);
        Assert.Contains(20.ToString("x24"), refused.Message);
        Assert.DoesNotContain(21.ToString("x24"), refused.Message);
        Assert.Contains(" and 5 more", refused.Message);
    }

    [Fact]
    public async Task UpdateThenDelete_TheDeleteWins()
    {
        await RunAsync(null, Update(First), Delete(First));

        Assert.Equal(EntityModOptions.Delete, Assert.Single(_written!).ModOption);
    }

    [Fact]
    public async Task DeleteUpdateDelete_TheLastDeleteWins()
    {
        await RunAsync(null, Delete(First), Update(First), Delete(First));

        Assert.Equal(EntityModOptions.Delete, Assert.Single(_written!).ModOption);
    }

    [Fact]
    public async Task DeleteOfOneEntity_AndUpdateOfAnother_AreBothWritten()
    {
        await RunAsync(null, Delete(First), Update(Second));

        Assert.Equal([EntityModOptions.Delete, EntityModOptions.Update], _written!.Select(u => u.ModOption));
    }

    /// <summary>Delete and insert of one RtId both reach the engine, which deletes before it inserts.</summary>
    [Fact]
    public async Task DeleteThenInsert_BothReachTheEngine()
    {
        await RunAsync(null, Delete(First), Insert(First));

        Assert.Equal([EntityModOptions.Insert, EntityModOptions.Delete], _written!.Select(u => u.ModOption));
        Assert.All(_written!, u => Assert.Equal(Id(First), u.GetRtEntityId()));
    }

    /// <summary>The update belongs to the entity the insert created again, not to the deleted one.</summary>
    [Fact]
    public async Task DeleteInsertUpdate_IsNotRefused()
    {
        await RunAsync(null, Delete(First), Insert(First), Update(First));

        Assert.Equal([EntityModOptions.Insert, EntityModOptions.Update], _written!.Select(u => u.ModOption));
    }

    public static TheoryData<string, string> TwoTypesOfOneCollection => new()
    {
        { "Test/Document", "Test/Invoice" },
        { "Test/Invoice", "Test/Document" },
        { "Test/Invoice", "Test/CreditNote" }
    };

    /// <summary>
    ///     A base type and its derived types share one collection, in which the RtId is the document id: the two changes
    ///     write the same document although they name different types.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwoTypesOfOneCollection))]
    public async Task DeleteThenUpdate_NamingTwoTypesOfOneCollection_FailsToo(string deletedAs, string updatedAs)
    {
        var refused = await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() =>
            RunAsync(CacheWithCollections(), null, Delete(new RtCkId<CkTypeId>(deletedAs)),
                Update(new RtCkId<CkTypeId>(updatedAs))));

        Assert.Equal([new RtEntityId(new RtCkId<CkTypeId>(deletedAs), new OctoObjectId(First))], refused.Entities);
        AssertNothingWritten();
    }

    /// <summary>Two collections can hold the same RtId: those are two entities, and the changes do not contradict.</summary>
    [Fact]
    public async Task DeleteThenUpdate_OfOneRtIdInTwoCollections_AreBothWritten()
    {
        await RunAsync(CacheWithCollections(), null, Delete(Document), Update(Other));

        Assert.Equal([EntityModOptions.Delete, EntityModOptions.Update], _written!.Select(u => u.ModOption));
    }

    /// <summary>A type the CK cache does not know has no known collection, so it matches only itself.</summary>
    [Fact]
    public async Task DeleteThenUpdate_NamingAnUnknownType_MatchesOnlyTheSameType()
    {
        await RunAsync(CacheWithCollections(), null, Delete(Document), Update(Unknown));
        Assert.Equal(2, _written!.Count);

        await Assert.ThrowsAsync<ApplyChangesDeleteThenUpdateException>(() =>
            RunAsync(CacheWithCollections(), null, Delete(Unknown), Update(Unknown)));
    }

    [Fact]
    public async Task DeleteInsertUpdate_NamingTwoTypesOfOneCollection_IsNotRefused()
    {
        await RunAsync(CacheWithCollections(), null, Delete(Document), Insert(Invoice), Update(Document));

        Assert.Equal([EntityModOptions.Insert, EntityModOptions.Update], _written!.Select(u => u.ModOption));
    }

    /// <summary>
    ///     The delete wins as it does for one type. Sent with it, the update would make the engine refuse the whole batch,
    ///     because it deletes first and does not change an archived entity.
    /// </summary>
    [Theory]
    [MemberData(nameof(TwoTypesOfOneCollection))]
    public async Task UpdateThenDelete_NamingTwoTypesOfOneCollection_TheDeleteWins(string updatedAs, string deletedAs)
    {
        await RunAsync(CacheWithCollections(), null, Update(new RtCkId<CkTypeId>(updatedAs)),
            Delete(new RtCkId<CkTypeId>(deletedAs)));

        var written = Assert.Single(_written!);
        Assert.Equal(EntityModOptions.Delete, written.ModOption);
        Assert.Equal(new RtEntityId(new RtCkId<CkTypeId>(deletedAs), new OctoObjectId(First)), written.GetRtEntityId());
    }

    [Fact]
    public async Task UpdateThenDelete_OfOneRtIdInTwoCollections_AreBothWritten_InTheOrderOfTheBatch()
    {
        await RunAsync(CacheWithCollections(), null, Update(Other), Delete(Document));

        Assert.Equal([EntityModOptions.Update, EntityModOptions.Delete], _written!.Select(u => u.ModOption));
    }
}
