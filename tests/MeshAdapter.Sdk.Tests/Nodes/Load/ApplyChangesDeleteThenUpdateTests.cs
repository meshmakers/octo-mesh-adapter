using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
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

    private async Task RunAsync(IPipelineExecutionMode? mode, params EntityUpdateInfo<RtEntity>[] updates)
    {
        var (dataContext, nodeContext, next) = PrepareTest(
            new ApplyChangesNodeConfiguration2 { EntityUpdatesPath = EntityUpdatesPath }, executionMode: mode);
        A.CallTo(() => dataContext.Get<List<EntityUpdateInfo<RtEntity>>>(EntityUpdatesPath)).Returns([.. updates]);

        await new ApplyChangesNode2(next, EtlContext, ReplacedCreateTestSupport.LoadedCacheWithoutReplacedTypes())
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
}
