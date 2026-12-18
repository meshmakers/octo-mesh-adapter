using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.MeshAdapter.Nodes.PipelineDataTransferObjects;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Extract;

/// <summary>
/// Regression test for review finding #6:
///
/// <see cref="GetAssociationTargetsNode"/>'s <c>GetOriginRtIds</c> helper resolved
/// <see cref="GetAssociationTargetsNodeConfiguration.OriginRtIdPath"/> via
/// <c>GetKind(path)</c> + <c>Get&lt;OctoObjectId?&gt;(path)</c> for non-array kinds.
/// For wildcard JSONPath expressions (e.g. <c>$.items[*].rtId</c>), <c>GetKind</c>
/// returned the kind of the first match (typically String) and the subsequent
/// <c>Get&lt;OctoObjectId?&gt;</c> returned only that first ID — silently collapsing
/// N-element wildcard expansions to a single origin ID. Same root cause as
/// finding #5; uses the same <c>EnumerateMatches</c>-based fix.
/// </summary>
public class GetAssociationTargetsNodeTests : SessionNodeTestBase
{
    private const string TestTenantId = "test-tenant";
    private static readonly RtCkId<CkTypeId> TestOriginCkTypeId = new("TestModel/OriginType");
    private static readonly RtCkId<CkTypeId> TestTargetCkTypeId = new("TestModel/TargetType");
    private static readonly RtCkId<CkAssociationRoleId> TestAssociationRoleId = new("TestModel/TestRole");


    public GetAssociationTargetsNodeTests()
    {

        A.CallTo(() => EtlContext.TenantId).Returns(TestTenantId);
    }

    [Fact]
    public async Task ProcessObjectAsync_WildcardOriginRtIdPath_ExpandsToAllMatchingIds()
    {
        const string json = """
            {
                "items": [
                    { "rtId": "000000000000000000000001" },
                    { "rtId": "000000000000000000000002" },
                    { "rtId": "000000000000000000000003" }
                ]
            }
            """;
        using var doc = JsonDocument.Parse(json);
        using var dataContext = new DataContextImpl(doc.RootElement);

        IEnumerable<OctoObjectId>? capturedOriginRtIds = null;
        var emptyResult = A.Fake<IMultipleOriginResultSet<RtEntity>>();
        A.CallTo(() => emptyResult.Count).Returns(0);
        A.CallTo(() => emptyResult.GetEnumerator()).Returns(
            new List<KeyValuePair<RtEntityId, IResultSet<RtEntity>>>().GetEnumerator());

        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync(
                Session,
                A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._,
                A<RtCkId<CkAssociationRoleId>>._,
                A<RtCkId<CkTypeId>>._,
                A<GraphDirections>._,
                A<IReadOnlyList<OctoObjectId>?>._,
                A<RtEntityQueryOptions>._,
                A<int?>._,
                A<int?>._))
            .Invokes(call => capturedOriginRtIds = call.Arguments.Get<IEnumerable<OctoObjectId>>(1))
            .Returns(Task.FromResult(emptyResult));

        var config = new GetAssociationTargetsNodeConfiguration
        {
            OriginRtIdPath = "$.items[*].rtId",
            OriginCkTypeId = TestOriginCkTypeId,
            TargetCkTypeId = TestTargetCkTypeId,
            AssociationRoleId = TestAssociationRoleId,
            GraphDirection = Meshmakers.Octo.MeshAdapter.Nodes.PipelineDataTransferObjects.GraphDirectionsDto.Outbound,
            TargetPath = "$.result"
        };
        var (nodeContext, next) = PrepareNode(dataContext, config, "GetAssociationTargets");
        var node = new GetAssociationTargetsNode(next, EtlContext, CkCache);

        await node.ProcessObjectAsync(dataContext, nodeContext);

        Assert.NotNull(capturedOriginRtIds);
        var ids = capturedOriginRtIds!.ToList();
        // Bug behavior: only the first match's rtId is passed.
        // Fixed behavior: all three matches are expanded.
        Assert.Equal(3, ids.Count);
        Assert.Contains(new OctoObjectId("000000000000000000000001"), ids);
        Assert.Contains(new OctoObjectId("000000000000000000000002"), ids);
        Assert.Contains(new OctoObjectId("000000000000000000000003"), ids);
    }

    [Fact]
    public async Task ProcessObjectAsync_ScalarOriginRtIdPath_ProducesSingleId()
    {
        // Sanity: non-wildcard scalar path still produces exactly one origin id.
        const string json = """{ "rtId": "000000000000000000000042" }""";
        using var doc = JsonDocument.Parse(json);
        using var dataContext = new DataContextImpl(doc.RootElement);

        IEnumerable<OctoObjectId>? capturedOriginRtIds = null;
        var emptyResult = A.Fake<IMultipleOriginResultSet<RtEntity>>();
        A.CallTo(() => emptyResult.GetEnumerator()).Returns(
            new List<KeyValuePair<RtEntityId, IResultSet<RtEntity>>>().GetEnumerator());

        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync(
                Session, A<IEnumerable<OctoObjectId>>._, A<RtCkId<CkTypeId>>._,
                A<RtCkId<CkAssociationRoleId>>._, A<RtCkId<CkTypeId>>._,
                A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Invokes(call => capturedOriginRtIds = call.Arguments.Get<IEnumerable<OctoObjectId>>(1))
            .Returns(Task.FromResult(emptyResult));

        var config = new GetAssociationTargetsNodeConfiguration
        {
            OriginRtIdPath = "$.rtId",
            OriginCkTypeId = TestOriginCkTypeId,
            TargetCkTypeId = TestTargetCkTypeId,
            AssociationRoleId = TestAssociationRoleId,
            GraphDirection = Meshmakers.Octo.MeshAdapter.Nodes.PipelineDataTransferObjects.GraphDirectionsDto.Outbound,
            TargetPath = "$.result"
        };
        var (nodeContext, next) = PrepareNode(dataContext, config, "GetAssociationTargets");
        var node = new GetAssociationTargetsNode(next, EtlContext, CkCache);

        await node.ProcessObjectAsync(dataContext, nodeContext);

        Assert.NotNull(capturedOriginRtIds);
        var ids = capturedOriginRtIds!.ToList();
        Assert.Single(ids);
        Assert.Equal(new OctoObjectId("000000000000000000000042"), ids[0]);
    }

    private static GetAssociationTargetsNodeConfiguration CompleteConfig(string? originRtIdPath) => new()
    {
        OriginRtIdPath = originRtIdPath,
        OriginCkTypeId = TestOriginCkTypeId,
        TargetCkTypeId = TestTargetCkTypeId,
        AssociationRoleId = TestAssociationRoleId,
        GraphDirection = Meshmakers.Octo.MeshAdapter.Nodes.PipelineDataTransferObjects.GraphDirectionsDto.Outbound,
        TargetPath = "$.result"
    };

    [Theory]
    [InlineData("""{ "items": [] }""", "$.items[*].rtId")]
    [InlineData("""{ "rtIds": [] }""", "$.rtIds")]
    public async Task ProcessObjectAsync_EmptyOriginList_SucceedsAndWritesEmptyArray(string json, string originRtIdPath)
    {
        // Criterion: an empty origin list lets the node succeed and writes an empty array to the target path.
        using var doc = JsonDocument.Parse(json);
        using var dataContext = new DataContextImpl(doc.RootElement);
        var (nodeContext, next) = PrepareNode(dataContext, CompleteConfig(originRtIdPath), "GetAssociationTargets");
        var node = new GetAssociationTargetsNode(next, EtlContext, CkCache);

        await node.ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(DataKind.Array, dataContext.GetKind("$.result"));
        Assert.Equal(0, dataContext.Length("$.result"));
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ProcessObjectAsync_NoOriginRtIdConfigured_FailsWithClearError()
    {
        // Criterion: missing configuration still fails with a clear error.
        using var doc = JsonDocument.Parse("""{ "items": [] }""");
        using var dataContext = new DataContextImpl(doc.RootElement);
        var (nodeContext, next) = PrepareNode(dataContext, CompleteConfig(null), "GetAssociationTargets");
        var node = new GetAssociationTargetsNode(next, EtlContext, CkCache);

        var ex = await Assert.ThrowsAsync<MeshAdapterPipelineExecutionException>(
            () => node.ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("originRtIdPath", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ProcessObjectAsync_EmptyOriginListWithoutAssociationRole_StillFailsWithClearError()
    {
        // Criterion: missing configuration still fails, also when the origin list is empty.
        using var doc = JsonDocument.Parse("""{ "items": [] }""");
        using var dataContext = new DataContextImpl(doc.RootElement);
        var config = CompleteConfig("$.items[*].rtId") with { AssociationRoleId = null };
        var (nodeContext, next) = PrepareNode(dataContext, config, "GetAssociationTargets");
        var node = new GetAssociationTargetsNode(next, EtlContext, CkCache);

        var ex = await Assert.ThrowsAsync<MeshAdapterPipelineExecutionException>(
            () => node.ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("associationRoleId", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    // ---- AB#10354: bounded reads per origin ----------------------------------------------------------------------

    private sealed class FakeMultipleOriginResultSet : Dictionary<RtEntityId, IResultSet<RtEntity>>,
        IMultipleOriginResultSet<RtEntity>;

    [Fact]
    public async Task ThreeOrigins_0_10_2500Targets_GroupedOutputComplete_ReadsBounded_ExhaustedOriginsNotReadAgain()
    {
        var empty = new OctoObjectId("0000000000000000000000a1");
        var ten = new OctoObjectId("0000000000000000000000a2");
        var many = new OctoObjectId("0000000000000000000000a3");
        List<RtEntity> Targets(int count, int offset) => Enumerable.Range(offset, count)
            .Select(i => new RtEntity(TestTargetCkTypeId, new OctoObjectId(i.ToString("x24")))).ToList();
        var targets = new Dictionary<OctoObjectId, List<RtEntity>>
        {
            [empty] = [], [ten] = Targets(10, 1), [many] = Targets(2500, 100)
        };
        var rounds = new List<(OctoObjectId[] Origins, int? Skip, int? Take)>();

        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync(Session, A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._, A<RtCkId<CkAssociationRoleId>>._, A<RtCkId<CkTypeId>>._,
                A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._, A<RtEntityQueryOptions>._, A<int?>._,
                A<int?>._))
            .ReturnsLazily(call =>
            {
                var origins = call.Arguments.Get<IEnumerable<OctoObjectId>>(1)!.ToArray();
                var skip = call.Arguments.Get<int?>(8);
                var take = call.Arguments.Get<int?>(9);
                rounds.Add((origins, skip, take));
                var result = new FakeMultipleOriginResultSet();
                foreach (var origin in origins.Where(o => targets[o].Count > 0))
                {
                    IEnumerable<RtEntity> page = targets[origin].Skip(skip ?? 0);
                    if (take is { } t)
                    {
                        page = page.Take(t);
                    }

                    result.Add(new RtEntityId(TestOriginCkTypeId, origin),
                        new ResultSet<RtEntity>(page.ToList(), targets[origin].Count, null, null));
                }

                return Task.FromResult<IMultipleOriginResultSet<RtEntity>>(result);
            });

        const string json = """
            { "items": [ { "rtId": "0000000000000000000000a1" }, { "rtId": "0000000000000000000000a2" },
                         { "rtId": "0000000000000000000000a3" } ] }
            """;
        using var doc = JsonDocument.Parse(json);
        using var dataContext = new DataContextImpl(doc.RootElement);
        var config = new GetAssociationTargetsNodeConfiguration
        {
            OriginRtIdPath = "$.items[*].rtId",
            OriginCkTypeId = TestOriginCkTypeId,
            TargetCkTypeId = TestTargetCkTypeId,
            AssociationRoleId = TestAssociationRoleId,
            GraphDirection = GraphDirectionsDto.Outbound,
            TargetPath = "$.result"
        };
        var (nodeContext, next) = PrepareNode(dataContext, config, "GetAssociationTargets");

        await new GetAssociationTargetsNode(next, EtlContext, CkCache).ProcessObjectAsync(dataContext, nodeContext);

        // Every read is bounded per origin; the exhausted origins are not read again.
        Assert.All(rounds, r => Assert.True(r.Take is not null and <= 1000));
        // Unsorted: the origin with more than one page is read again from the start in rtId order (CodeRabbit).
        Assert.Equal([empty, ten, many], rounds[0].Origins);
        Assert.Equal(4, rounds.Count);
        Assert.All(rounds.Skip(1), r => Assert.Equal([many], r.Origins));
        Assert.Equal([0, 1000, 2000], rounds.Skip(1).Select(r => r.Skip ?? -1));

        // The grouped output: same targets, same order, no duplicates, none missing.
        var groups = dataContext.Get<JsonArray>("$.result")!;
        Assert.Equal(2, groups.Count);
        Assert.Equal(ten.ToString(), groups[0]!["OriginRtId"]!.GetValue<string>());
        Assert.Equal(10, groups[0]!["Items"]!.AsArray().Count);
        Assert.Equal(many.ToString(), groups[1]!["OriginRtId"]!.GetValue<string>());
        Assert.Equal(2500, groups[1]!["TotalCount"]!.GetValue<long>());
        Assert.Equal(targets[many].Select(e => e.RtId.ToString()),
            groups[1]!["Items"]!.AsArray().Select(i => i!["RtId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task GraphDirectionAny_MorePagesOnOneSide_ReadsEachDirectionInBoundedPages_MergesLikeTheEngine()
    {
        // Kassandra round 1: the engine's Any read returns a page of each direction in one result, so a full inbound
        // page next to a short outbound one looked short and the rest of the inbound targets was lost. The node reads
        // each direction on its own and merges like the engine: inbound first, then outbound, every target once, the
        // totals summed.
        var origin = new OctoObjectId("0000000000000000000000b1");
        List<RtEntity> Targets(int count, int offset) => Enumerable.Range(offset, count)
            .Select(i => new RtEntity(TestTargetCkTypeId, new OctoObjectId(i.ToString("x24")))).ToList();
        var inbound = Targets(1200, 1000);
        // One target is reachable on both ends of the role (a symmetric association): the engine lists it once.
        var shared = inbound[1100];
        var outbound = Targets(10, 5000).Prepend(shared).ToList();
        var reads = new List<(GraphDirections Direction, int? Skip, int? Take)>();

        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync(Session, A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._, A<RtCkId<CkAssociationRoleId>>._, A<RtCkId<CkTypeId>>._,
                A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._, A<RtEntityQueryOptions>._, A<int?>._,
                A<int?>._))
            .ReturnsLazily(call =>
            {
                var direction = call.Arguments.Get<GraphDirections>(5);
                var skip = call.Arguments.Get<int?>(8);
                var take = call.Arguments.Get<int?>(9);
                reads.Add((direction, skip, take));
                var side = direction == GraphDirections.Inbound ? inbound : outbound;
                var result = new FakeMultipleOriginResultSet
                {
                    [new RtEntityId(TestOriginCkTypeId, origin)] = new ResultSet<RtEntity>(
                        side.Skip(skip ?? 0).Take(take ?? int.MaxValue).ToList(), side.Count, null, null)
                };
                return Task.FromResult<IMultipleOriginResultSet<RtEntity>>(result);
            });

        const string json = """{ "rtId": "0000000000000000000000b1" }""";
        using var doc = JsonDocument.Parse(json);
        using var dataContext = new DataContextImpl(doc.RootElement);
        var config = new GetAssociationTargetsNodeConfiguration
        {
            OriginRtIdPath = "$.rtId",
            OriginCkTypeId = TestOriginCkTypeId,
            TargetCkTypeId = TestTargetCkTypeId,
            AssociationRoleId = TestAssociationRoleId,
            GraphDirection = GraphDirectionsDto.Any,
            TargetPath = "$.result"
        };
        var (nodeContext, next) = PrepareNode(dataContext, config, "GetAssociationTargets");

        await new GetAssociationTargetsNode(next, EtlContext, CkCache).ProcessObjectAsync(dataContext, nodeContext);

        // Each direction on its own, every read bounded; the short outbound side is read once.
        Assert.DoesNotContain(reads, r => r.Direction == GraphDirections.Any);
        Assert.All(reads, r => Assert.True(r.Take is not null and <= 1000));
        Assert.Equal(
            [(GraphDirections.Inbound, 0, 1000), (GraphDirections.Inbound, 0, 1000), (GraphDirections.Inbound, 1000, 1000)],
            reads.Where(r => r.Direction == GraphDirections.Inbound).Select(r => (r.Direction, r.Skip, r.Take)));
        Assert.Single(reads, r => r.Direction == GraphDirections.Outbound);

        // The engine's merge of one unbounded Any read: inbound, then outbound without the shared target; totals summed.
        var expected = inbound.Concat(outbound.Where(t => t.RtId != shared.RtId)).Select(e => e.RtId.ToString());
        var group = Assert.Single(dataContext.Get<JsonArray>("$.result")!)!;
        Assert.Equal(1211, group["TotalCount"]!.GetValue<long>());
        Assert.Equal(expected, group["Items"]!.AsArray().Select(i => i!["RtId"]!.GetValue<string>()));
    }

    private static (INodeContext nodeContext, NodeDelegate next) PrepareNode<TConfig>(
        IDataContext dataContext, TConfig config, string nodeName) where TConfig : INodeConfiguration
    {
        var logger = A.Fake<IPipelineLogger>();
        var rootNodeContext = NodeContext.CreateRootNodeContext(
            new ServiceCollection().BuildServiceProvider(),
            logger,
            dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode(nodeName, 0, config!, dataContext);
        var next = A.Fake<NodeDelegate>();
        return (nodeContext, next);
    }

    // ---- AB#11347: the limit per origin ---------------------------------------------------------------------------

    private static List<RtEntity> TargetEntities(int count, int offset) => Enumerable.Range(offset, count)
        .Select(i => new RtEntity(TestTargetCkTypeId, new OctoObjectId(i.ToString("x24")))).ToList();

    /// <summary>Runs the node on origins a1, a2, ... with the given inbound and outbound target counts.</summary>
    private async Task<(JsonArray? Groups, List<(int? Skip, int? Take)> Reads)> RunWithLimitAsync(
        RuntimeReadGuardOptions options, (int Inbound, int Outbound)[] origins, GraphDirectionsDto direction)
    {
        var ids = origins.Select((_, i) => new OctoObjectId((0xa1 + i).ToString("x24"))).ToArray();
        var reads = new List<(int? Skip, int? Take)>();
        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync(Session, A<IEnumerable<OctoObjectId>>._,
                A<RtCkId<CkTypeId>>._, A<RtCkId<CkAssociationRoleId>>._, A<RtCkId<CkTypeId>>._,
                A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._, A<RtEntityQueryOptions>._, A<int?>._,
                A<int?>._))
            .ReturnsLazily(call =>
            {
                var skip = call.Arguments.Get<int?>(8);
                var take = call.Arguments.Get<int?>(9);
                reads.Add((skip, take));
                var result = new FakeMultipleOriginResultSet();
                foreach (var origin in call.Arguments.Get<IEnumerable<OctoObjectId>>(1)!)
                {
                    var counts = origins[Array.IndexOf(ids, origin)];
                    var targets = call.Arguments.Get<GraphDirections>(5) == GraphDirections.Inbound
                        ? TargetEntities(counts.Inbound, 10_000)
                        : TargetEntities(counts.Outbound, 20_000);
                    if (targets.Count > 0)
                    {
                        // The engine's total also counts edges to archived targets: it must not decide.
                        result.Add(new RtEntityId(TestOriginCkTypeId, origin), new ResultSet<RtEntity>(
                            targets.Skip(skip ?? 0).Take(take ?? int.MaxValue).ToList(), targets.Count + 7, null, null));
                    }
                }

                return Task.FromResult<IMultipleOriginResultSet<RtEntity>>(result);
            });

        using var doc = JsonDocument.Parse(
            $$"""{ "items": [ {{string.Join(",", ids.Select(i => $$"""{ "rtId": "{{i}}" }"""))}} ] }""");
        using var dataContext = new DataContextImpl(doc.RootElement);
        var (nodeContext, next) = PrepareNode(dataContext, new GetAssociationTargetsNodeConfiguration
        {
            OriginRtIdPath = "$.items[*].rtId",
            OriginCkTypeId = TestOriginCkTypeId,
            TargetCkTypeId = TestTargetCkTypeId,
            AssociationRoleId = TestAssociationRoleId,
            GraphDirection = direction,
            TargetPath = "$.result"
        }, "GetAssociationTargets");
        using var cap = new ReadCapPaging(options, options.MaxTake);
        await new GetAssociationTargetsNode(next, EtlContext, CkCache, cap.Paging)
            .ProcessObjectAsync(dataContext, nodeContext);
        return (dataContext.Get<JsonArray>("$.result"), reads);
    }

    [Theory]
    // first origin, second origin, DefaultTake, MaxResultTake, complete
    [InlineData(5, 24, 25, 50, true)]
    [InlineData(5, 25, 25, 50, true)]
    [InlineData(5, 26, 25, 50, false)]
    [InlineData(20, 20, 25, 50, true)] // per origin, not the sum
    [InlineData(5, 50, null, 50, true)] // no default: the maximum, never a refusal
    [InlineData(5, 51, null, 50, false)]
    [InlineData(5, 10, null, null, true)] // neither: MaxTake
    [InlineData(5, 11, null, null, false)]
    [InlineData(1, 3, 3, 50, true)] // a limit below the page size
    [InlineData(1, 4, 3, 50, false)]
    public async Task Enforce_IsCompleteUpToTheLimitPerOrigin_AndFailsAboveIt(int first, int second, int? defaultTake,
        int? maxResultTake, bool complete)
    {
        var options = new RuntimeReadGuardOptions
        {
            Mode = "Enforce", MaxTake = 10, DefaultTake = defaultTake, MaxResultTake = maxResultTake
        };

        if (complete)
        {
            var (groups, _) = await RunWithLimitAsync(options, [(0, first), (0, second)], GraphDirectionsDto.Outbound);
            Assert.Equal([first, second], groups!.Select(g => g!["Items"]!.AsArray().Count));
            return;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunWithLimitAsync(options, [(0, first), (0, second)], GraphDirectionsDto.Outbound));
        Assert.StartsWith("RUNTIME_READ_LIMIT_EXCEEDED:", error.Message);
        Assert.Contains("GetAssociationTargets@1", error.Message);
        Assert.Contains("0000000000000000000000a2", error.Message);
    }

    [Theory]
    [InlineData(12, 13, true)]
    [InlineData(13, 13, false)] // each direction within the limit, the origin above it
    [InlineData(26, 0, false)]
    [InlineData(0, 26, false)]
    public async Task Enforce_DirectionAny_TheLimitHoldsForBothDirectionsTogether(int inbound, int outbound,
        bool complete)
    {
        var options = new RuntimeReadGuardOptions { Mode = "Enforce", MaxTake = 10, DefaultTake = 25, MaxResultTake = 50 };

        if (complete)
        {
            var (groups, _) = await RunWithLimitAsync(options, [(inbound, outbound)], GraphDirectionsDto.Any);
            Assert.Equal(inbound + outbound, Assert.Single(groups!)!["Items"]!.AsArray().Count);
            return;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            RunWithLimitAsync(options, [(inbound, outbound)], GraphDirectionsDto.Any));
        Assert.StartsWith("RUNTIME_READ_LIMIT_EXCEEDED:", error.Message);
    }

    [Theory]
    [InlineData("Warn", 3, 5)]
    [InlineData("Warn", null, null)]
    [InlineData("Off", 3, 5)]
    public async Task WarnAndOff_WithAndWithoutLimits_ReturnEveryTarget(string mode, int? defaultTake,
        int? maxResultTake)
    {
        var (groups, reads) = await RunWithLimitAsync(new RuntimeReadGuardOptions
        {
            Mode = mode, MaxTake = 10, DefaultTake = defaultTake, MaxResultTake = maxResultTake
        }, [(0, 2), (0, 60)], GraphDirectionsDto.Outbound);

        Assert.Equal([2, 60], groups!.Select(g => g!["Items"]!.AsArray().Count));
        Assert.All(reads, r => Assert.Equal(10, r.Take));
    }
}
