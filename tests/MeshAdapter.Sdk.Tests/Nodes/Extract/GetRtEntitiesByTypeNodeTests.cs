using System.Text.Json;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;

namespace MeshAdapter.Sdk.Tests.Nodes.Extract;

public class GetRtEntitiesByTypeNodeTests : SessionNodeTestBase
{
    private static readonly RtCkId<CkTypeId> TestCkTypeId = new("TestModel/TestType");


    public GetRtEntitiesByTypeNodeTests()
    {

    }

    private GetRtEntitiesByTypeNode CreateNode(NodeDelegate next)
    {
        return new GetRtEntitiesByTypeNode(next, EtlContext, CkCache);
    }

    private static IResultSet<RtEntity> CreateResultSet(params RtEntity[] entities)
    {
        var resultSet = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => resultSet.Items).Returns(entities.ToList());
        A.CallTo(() => resultSet.TotalCount).Returns(entities.Length);
        return resultSet;
    }

    private void SetupGetRtEntitiesByType(IResultSet<RtEntity> resultSet)
    {
        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._,
                A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._,
                A<int?>._,
                A<int?>._))
            .Returns(resultSet);
    }

    [Fact]
    public async Task ProcessObjectAsync_WithCkTypeId_QueriesRepository()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        var entity = new RtEntity(TestCkTypeId, new OctoObjectId("000000000000000000000001"));
        SetupGetRtEntitiesByType(CreateResultSet(entity));

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._,
                TestCkTypeId,
                A<RtEntityQueryOptions>._,
                A<int?>._,
                A<int?>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_WithCkTypeId_SetsResultOnDataContext()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        var entity = new RtEntity(TestCkTypeId, new OctoObjectId("000000000000000000000001"));
        SetupGetRtEntitiesByType(CreateResultSet(entity));

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => dataContext.Set(
                "$.result",
                A<IResultSet<RtEntity>?>._,
                A<DocumentModes>._,
                A<ValueKinds>._,
                A<TargetValueWriteModes>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_CallsNext()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        SetupGetRtEntitiesByType(CreateResultSet());

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        VerifyNextCalled(next, dataContext, nodeContext);
    }

    [Fact]
    public async Task ProcessObjectAsync_WithCkTypeIdPath_ResolvesCkTypeIdFromDataContext()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeIdPath = "$.typeId",
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        SetupGetSimpleValueByPath(dataContext, "$.typeId", "TestModel/ResolvedType");
        SetupGetRtEntitiesByType(CreateResultSet());

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._,
                new RtCkId<CkTypeId>("TestModel/ResolvedType"),
                A<RtEntityQueryOptions>._,
                A<int?>._,
                A<int?>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_WithNoCkTypeIdAndNoCkTypeIdPath_Throws()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        var node = CreateNode(next);

        // AB#6933: still a failure (as before), now with the stable code of the node validation.
        var ex = await Assert.ThrowsAsync<RtEntitySelectionException>(
            () => node.ProcessObjectAsync(dataContext, nodeContext));
        Assert.Equal(RtEntitySelectionReasons.CkTypeOrCkInterfaceRequired, ex.Reason);
    }

    [Fact]
    public async Task ProcessObjectAsync_WithSkipAndTake_PassesValuesToRepository()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result",
            Skip = 10,
            Take = 20
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        SetupGetRtEntitiesByType(CreateResultSet());

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._,
                TestCkTypeId,
                A<RtEntityQueryOptions>._,
                10,
                20))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_StartsAndCommitsTransaction()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        SetupGetRtEntitiesByType(CreateResultSet());

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => Session.StartTransaction()).MustHaveHappenedOnceExactly();
        A.CallTo(() => Session.CommitTransactionAsync()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_WithEmptyResult_StillSetsValueAndCallsNext()
    {
        var config = new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId,
            TargetPath = "$.result"
        };
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);

        SetupGetRtEntitiesByType(CreateResultSet());

        var node = CreateNode(next);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => dataContext.Set(
                "$.result",
                A<IResultSet<RtEntity>?>._,
                A<DocumentModes>._,
                A<ValueKinds>._,
                A<TargetValueWriteModes>._))
            .MustHaveHappenedOnceExactly();

        VerifyNextCalled(next, dataContext, nodeContext);
    }

    // ---- AB#10354: bounded pages ---------------------------------------------------------------------------------

    /// <summary>
    ///     Serves the type's entities from memory for both read overloads (with and without count) and records the
    ///     skip/take of every read the node sends.
    /// </summary>
    private List<(int? Skip, int? Take)> GivenTypeWithEntities(int count)
    {
        var all = Enumerable.Range(1, count)
            .Select(i => new RtEntity(TestCkTypeId, new OctoObjectId(i.ToString("x24")))).ToList();
        var calls = new List<(int? Skip, int? Take)>();

        IResultSet<RtEntity> Slice(int? skip, int? take, bool countTotal)
        {
            calls.Add((skip, take));
            IEnumerable<RtEntity> items = all.Skip(skip ?? 0);
            if (take is { } t)
            {
                items = items.Take(t);
            }

            var page = items.ToList();
            return new ResultSet<RtEntity>(page, countTotal ? all.Count : (skip ?? 0) + page.Count, null, null);
        }

        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> _, RtEntityQueryOptions _, int? skip, int? take) =>
                Task.FromResult(Slice(skip, take, true)));
        A.CallTo(() => TenantRepository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._, A<bool>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> _, RtEntityQueryOptions _, int? skip, int? take,
                bool countTotal) => Task.FromResult(Slice(skip, take, countTotal)));
        return calls;
    }

    private async Task<IResultSet<RtEntity>?> RunAsync(GetRtEntitiesByTypeNodeConfiguration config)
    {
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(config);
        IResultSet<RtEntity>? result = null;
        A.CallTo(() => dataContext.Set("$.result", A<IResultSet<RtEntity>?>._, A<DocumentModes>._,
                A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes((string _, IResultSet<RtEntity>? value, DocumentModes _, ValueKinds _,
                TargetValueWriteModes _) => result = value);

        await CreateNode(next).ProcessObjectAsync(dataContext, nodeContext);
        return result;
    }

    [Fact]
    public async Task MissingTake_2500Entities_ReturnsAll_AndEveryEngineReadHasTakeAtMostThePageSize()
    {
        var calls = GivenTypeWithEntities(2500);

        var result = await RunAsync(new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId, TargetPath = "$.result"
        });

        Assert.Equal(2500, result!.Items.Select(e => e.RtId).Distinct().Count());
        Assert.Equal(2500, result.Items.Count());
        Assert.Equal(2500, result.TotalCount);
        Assert.All(calls, c => Assert.True(c.Take is not null and <= 1000));
        Assert.Equal([(0, 1000), (1000, 1000), (2000, 1000)], calls);
    }

    [Fact]
    public async Task Take5_IsOneReadAsBefore()
    {
        var calls = GivenTypeWithEntities(2500);

        var result = await RunAsync(new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId, TargetPath = "$.result", Take = 5
        });

        Assert.Equal(5, result!.Items.Count());
        Assert.Equal([((int?)null, (int?)5)], calls);
    }

    [Fact]
    public async Task Take5000Skip100_ReturnsEntities101To5100_InBoundedPages()
    {
        var calls = GivenTypeWithEntities(6000);

        var result = await RunAsync(new GetRtEntitiesByTypeNodeConfiguration
        {
            CkTypeId = TestCkTypeId, TargetPath = "$.result", Skip = 100, Take = 5000
        });

        Assert.Equal(Enumerable.Range(101, 5000).Select(i => new OctoObjectId(i.ToString("x24"))),
            result!.Items.Select(e => e.RtId));
        Assert.All(calls, c => Assert.True(c.Take <= 1000));
        Assert.Equal(5, calls.Count);
    }

    [Fact]
    public async Task ConfiguredPageSize_IsUsed()
    {
        var calls = GivenTypeWithEntities(600);
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(
            new GetRtEntitiesByTypeNodeConfiguration { CkTypeId = TestCkTypeId, TargetPath = "$.result" });
        var paging = new RtReadPaging(() => 250, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        await new GetRtEntitiesByTypeNode(next, EtlContext, CkCache, paging)
            .ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal([(0, 250), (250, 250), (500, 250)], calls);
    }

    // ---- The read cap wired into the node ---------------------------------------------------------------

    private async Task<IResultSet<RtEntity>?> RunWithCapAsync(RuntimeReadGuardOptions options, int? take,
        int? skip = null)
    {
        using var cap = new ReadCapPaging(options);
        var (dataContext, nodeContext, next) = PrepareTest<GetRtEntitiesByTypeNodeConfiguration>(
            new GetRtEntitiesByTypeNodeConfiguration
            {
                CkTypeId = TestCkTypeId, TargetPath = "$.result", Take = take, Skip = skip
            });
        IResultSet<RtEntity>? result = null;
        A.CallTo(() => dataContext.Set("$.result", A<IResultSet<RtEntity>?>._, A<DocumentModes>._,
                A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes((string _, IResultSet<RtEntity>? value, DocumentModes _, ValueKinds _,
                TargetValueWriteModes _) => result = value);

        await new GetRtEntitiesByTypeNode(next, EtlContext, CkCache, cap.Paging)
            .ProcessObjectAsync(dataContext, nodeContext);
        return result;
    }

    // AB#11347: without take the result is complete up to the limit, and the node fails above it. Never a part.
    [Theory]
    // entities, skip, DefaultTake, MaxResultTake, complete
    [InlineData(1499, null, 1500, 5000, true)]
    [InlineData(1500, null, 1500, 5000, true)]
    [InlineData(1501, null, 1500, 5000, false)]
    [InlineData(5000, null, 1500, 5000, false)]
    [InlineData(1510, 10, 1500, 5000, true)]
    [InlineData(1511, 10, 1500, 5000, false)]
    [InlineData(1000, null, 2000, null, true)] // the default is bounded by MaxTake
    [InlineData(1001, null, 2000, null, false)]
    [InlineData(3, null, 3, 5000, true)] // a limit below the page size
    [InlineData(4, null, 3, 5000, false)]
    public async Task Enforce_WithoutTake_IsCompleteUpToTheLimit_AndFailsAboveIt(int entities, int? skip,
        int defaultTake, int? maxResultTake, bool complete)
    {
        var calls = GivenTypeWithEntities(entities);
        var options = new RuntimeReadGuardOptions
        {
            Mode = "Enforce", MaxTake = 1000, DefaultTake = defaultTake, MaxResultTake = maxResultTake
        };

        if (complete)
        {
            var result = await RunWithCapAsync(options, null, skip);
            Assert.Equal(entities - (skip ?? 0), result!.Items.Count());
        }
        else
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunWithCapAsync(options, null, skip));
            Assert.StartsWith("RUNTIME_READ_LIMIT_EXCEEDED:", error.Message);
            Assert.Contains("GetRtEntitiesByType@1", error.Message);
            Assert.Contains(TestCkTypeId.ToString(), error.Message);
            Assert.Single(calls); // the total of the first page decides
        }

        Assert.All(calls, c => Assert.True(c.Take is > 0 and <= 1000));
    }

    [Theory]
    [InlineData("Enforce", 5)]
    [InlineData("Enforce", 1200)]
    [InlineData("Warn", 1200)]
    public async Task ATakeOfTheAuthor_ReturnsAtMostThatMany_AlsoWhenMoreMatch(string mode, int take)
    {
        GivenTypeWithEntities(2500);

        var result = await RunWithCapAsync(
            new RuntimeReadGuardOptions { Mode = mode, DefaultTake = 1000, MaxResultTake = 1200 }, take);

        Assert.Equal(take, result!.Items.Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1001)]
    public async Task Cap_Enforce_RefusesBeforeAnyRead(int? take)
    {
        var calls = GivenTypeWithEntities(2500);

        var error = await Assert.ThrowsAsync<RuntimeReadUnboundedException>(() =>
            RunWithCapAsync(new RuntimeReadGuardOptions { Mode = "Enforce" }, take));

        Assert.Empty(calls);
        Assert.Equal("GetRtEntitiesByType@1", error.NodeType);
        Assert.Equal(1000, error.Limit);
    }

    [Theory]
    [InlineData(null, 300, 400)]
    [InlineData(2400, 300, 400)]
    [InlineData(null, null, 400)]
    [InlineData(null, 300, null)]
    public async Task Warn_WithPlannedLimits_ChangesNoResult(int? take, int? defaultTake, int? maxResultTake)
    {
        GivenTypeWithEntities(2500);

        var result = await RunWithCapAsync(
            new RuntimeReadGuardOptions { DefaultTake = defaultTake, MaxResultTake = maxResultTake }, take);

        Assert.Equal(Enumerable.Range(1, take ?? 2500).Select(i => new OctoObjectId(i.ToString("x24"))),
            result!.Items.Select(e => e.RtId));
    }

    [Fact]
    public async Task Cap_Defaults_KeepTheWholeResult()
    {
        GivenTypeWithEntities(2500);

        var result = await RunWithCapAsync(new RuntimeReadGuardOptions(), null);

        Assert.Equal(2500, result!.Items.Count());
    }
}
