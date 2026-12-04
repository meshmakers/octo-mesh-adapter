using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Logging;

namespace MeshAdapter.Sdk.Tests.Common;

/// <summary>
///     AB#10354: <see cref="RtReadPaging" /> - every read it sends has a take of at most the page size, the merged result
///     is the result of one unbounded read, an explicit skip/take keeps its meaning, and a read of more than one page
///     emits the paged-read event.
/// </summary>
public class RtReadPagingTests
{
    private static readonly RtCkId<CkTypeId> CkType = new("TestModel/TestType");

    private static readonly PagedReadSignal Signal = new("GetRtEntitiesByType@1", "node-0", "tenant", "TestModel/TestType");

    private readonly RecordingLogger _logger = new();

    private RtReadPaging Paging(int pageSize = 1000) => new(() => pageSize, _logger);

    private static List<RtEntity> Entities(int count) => Enumerable.Range(1, count)
        .Select(i => new RtEntity(CkType, new OctoObjectId(i.ToString("x24"))))
        .ToList();

    /// <summary>An in-memory engine read: the slice of <paramref name="all" /> for skip/take, every call recorded.</summary>
    private static Func<int?, int?, bool, Task<IResultSet<RtEntity>>> Engine(List<RtEntity> all,
        List<(int? Skip, int? Take, bool Count)> calls) => (skip, take, count) =>
    {
        calls.Add((skip, take, count));
        IEnumerable<RtEntity> items = all.Skip(skip ?? 0);
        if (take is { } t)
        {
            items = items.Take(t);
        }

        var page = items.ToList();
        var total = count ? all.Count : page.Count == 0 ? 0 : (skip ?? 0) + page.Count;
        return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(page, total, null, null));
    };

    [Fact]
    public async Task MissingTake_ReturnsEveryEntityOnce_AndEveryReadIsBounded()
    {
        var all = Entities(2500);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging().ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(all.Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.Equal(2500, result.TotalCount);
        Assert.All(calls, c => Assert.True(c.Take is not null and <= 1000));
        Assert.Equal([(0, 1000, true), (1000, 1000, false), (2000, 1000, false)], calls);
    }

    [Fact]
    public async Task MissingTake_ExactMultipleOfPageSize_StopsAtTheTotalWithoutAnEmptyRead()
    {
        var all = Entities(2000);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging().ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(2000, result.Items.Count());
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task SmallTake_IsOneReadWithTheCallersSkipAndTake()
    {
        var all = Entities(2500);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging().ReadAsync(3, 5, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(all.Skip(3).Take(5).Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.Equal([(3, 5, true)], calls);
    }

    [Fact]
    public async Task TakeAtPageSize_IsOneRead()
    {
        var all = Entities(2500);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        await Paging().ReadAsync(null, 1000, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal([((int?)null, (int?)1000, true)], calls);
    }

    [Fact]
    public async Task LargeTakeWithSkip_ReturnsExactlyTheRequestedSlice_InBoundedPages()
    {
        var all = Entities(6000);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging().ReadAsync(100, 5000, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        // Entities 101-5100 of the order.
        Assert.Equal(all.Skip(100).Take(5000).Select(e => e.RtId), result.Items.Select(e => e.RtId));
        // The total is the total of the type, as for one read with skip/take.
        Assert.Equal(6000, result.TotalCount);
        Assert.All(calls, c => Assert.True(c.Take <= 1000));
        Assert.Equal(5, calls.Count);
        Assert.Equal((100, 1000, true), calls[0]);
        Assert.Equal((4100, 1000, false), calls[^1]);
    }

    [Fact]
    public async Task LargeTake_ShorterResult_StopsAtTheShortPage()
    {
        var all = Entities(1500);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging().ReadAsync(null, 5000, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(1500, result.Items.Count());
        Assert.Equal([(0, 1000, true), (1000, 1000, false)], calls);
    }

    [Fact]
    public async Task TotalBelowTheEntitiesRead_NeverEndsTheReadEarly()
    {
        var all = Entities(2500);
        var calls = new List<(int? Skip, int? Take, bool Count)>();
        var engine = Engine(all, calls);

        // A first page that reports a total contradicting its full page (e.g. a fake) must not stop the read.
        var result = await Paging().ReadAsync(null, null, RtEntityQueryOptions.Create(),
            async (skip, take, count) =>
            {
                var page = await engine(skip, take, count);
                return count ? new ResultSet<RtEntity>(page.Items, 1, null, null) : page;
            }, Signal);

        Assert.Equal(2500, result.Items.Count());
    }

    [Fact]
    public void PageSize_IsTheGuardLimit_AndFallsBackToTheDefaultBelowOne()
    {
        Assert.Equal(250, Paging(250).PageSize);
        Assert.Equal(1000, Paging(0).PageSize);
        Assert.Equal(1000, Paging(-5).PageSize);
        Assert.Equal(1000, RtReadPaging.Default.PageSize);
    }

    [Fact]
    public async Task PagedRead_UsesTheConfiguredPageSize()
    {
        var all = Entities(600);
        var calls = new List<(int? Skip, int? Take, bool Count)>();

        var result = await Paging(250).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls),
            Signal);

        Assert.Equal(600, result.Items.Count());
        Assert.Equal([(0, 250, true), (250, 250, false), (500, 250, false)], calls);
    }

    [Fact]
    public async Task PagedRead_WithCallerSort_GetsTheRtIdTiebreak_InTheDirectionOfTheLastKey()
    {
        var options = RtEntityQueryOptions.Create().SortOrder("name", SortOrders.Descending);

        await Paging().ReadAsync(null, null, options, Engine(Entities(10), []), Signal);

        Assert.Equal([("name", SortOrders.Descending), ("rtId", SortOrders.Descending)],
            options.SortOrders!.Select(s => (s.AttributePath, s.SortOrder)));
    }

    [Fact]
    public async Task PagedRead_WithoutCallerSort_AddsNoSort()
    {
        var options = RtEntityQueryOptions.Create();

        await Paging().ReadAsync(null, null, options, Engine(Entities(10), []), Signal);

        Assert.Null(options.SortOrders);
    }

    [Fact]
    public async Task PagedRead_SortAlreadyOnRtId_IsNotChanged()
    {
        var options = RtEntityQueryOptions.Create().SortOrder("name", SortOrders.Ascending)
            .SortOrder("rtId", SortOrders.Ascending);

        await Paging().ReadAsync(null, null, options, Engine(Entities(10), []), Signal);

        Assert.Equal(2, options.SortOrders!.Count);
    }

    [Fact]
    public async Task SingleRead_KeepsTheCallersSortAsItIs()
    {
        var options = RtEntityQueryOptions.Create().SortOrder("name", SortOrders.Ascending);

        await Paging().ReadAsync(null, 10, options, Engine(Entities(10), []), Signal);

        Assert.Single(options.SortOrders!);
    }

    [Fact]
    public async Task ReadOfMoreThanOnePage_EmitsThePagedReadEvent_WithNodeTypeAndTotal()
    {
        await Paging().ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(2500), []), Signal);

        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(RtReadPaging.PagedReadEvent, entry.EventId);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(new KeyValuePair<string, object?>("TotalCount", 2500L), entry.Properties);
        Assert.Contains(new KeyValuePair<string, object?>("Pages", 3), entry.Properties);
        Assert.Contains(new KeyValuePair<string, object?>("NodeType", "GetRtEntitiesByType@1"), entry.Properties);
        Assert.Contains(new KeyValuePair<string, object?>("CkTypeId", "TestModel/TestType"), entry.Properties);
    }

    [Fact]
    public async Task ReadOfOnePage_EmitsNoEvent()
    {
        await Paging().ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(999), []), Signal);
        await Paging().ReadAsync(null, 5, RtEntityQueryOptions.Create(), Engine(Entities(999), []), Signal);

        Assert.Empty(_logger.Entries);
    }

    // ---- association targets per origin -------------------------------------------------------------------------

    private static readonly RtCkId<CkTypeId> OriginType = new("TestModel/OriginType");

    /// <summary>
    ///     An in-memory multiple-origin association read: skip/take per origin over each origin's targets; every round
    ///     records the origins it was asked for with skip and take.
    /// </summary>
    private static Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>>
        AssociationEngine(IReadOnlyDictionary<OctoObjectId, List<RtEntity>> targets,
            List<(OctoObjectId[] Origins, int Skip, int Take)> rounds) => (origins, skip, take) =>
    {
        rounds.Add((origins.ToArray(), skip, take));
        var result = new FakeMultipleOriginResultSet();
        foreach (var origin in origins)
        {
            var all = targets[origin];
            if (all.Count == 0)
            {
                // The engine returns no group for an origin without targets.
                continue;
            }

            result.Add(new RtEntityId(OriginType, origin),
                new ResultSet<RtEntity>(all.Skip(skip).Take(take).ToList(), all.Count, null, null));
        }

        return Task.FromResult<IMultipleOriginResultSet<RtEntity>>(result);
    };

    [Fact]
    public async Task PerOrigin_ReturnsEveryTargetOnce_ReadsBounded_AndDropsExhaustedOrigins()
    {
        var empty = new OctoObjectId("0000000000000000000000a1");
        var ten = new OctoObjectId("0000000000000000000000a2");
        var many = new OctoObjectId("0000000000000000000000a3");
        var targets = new Dictionary<OctoObjectId, List<RtEntity>>
        {
            [empty] = [],
            [ten] = Entities(10),
            [many] = Entities(2500)
        };
        var rounds = new List<(OctoObjectId[] Origins, int Skip, int Take)>();

        var result = await Paging().ReadPerOriginAsync([empty, ten, many], RtEntityQueryOptions.Create(),
            AssociationEngine(targets, rounds), Signal);

        Assert.Equal([ten, many], result.Select(r => r.Origin.RtId));
        Assert.Equal(targets[ten].Select(e => e.RtId), result[0].Items.Select(e => e.RtId));
        Assert.Equal(targets[many].Select(e => e.RtId), result[1].Items.Select(e => e.RtId));
        Assert.Equal(2500, result[1].TotalCount);

        Assert.All(rounds, r => Assert.True(r.Take <= 1000));
        // Unsorted: the origin with more than one page is read again from the start in rtId order.
        Assert.Equal([empty, ten, many], rounds[0].Origins);
        Assert.Equal(4, rounds.Count);
        Assert.All(rounds.Skip(1), r => Assert.Equal([many], r.Origins));
        Assert.Equal([0, 1000, 2000], rounds.Skip(1).Select(r => r.Skip));
    }

    [Fact]
    public async Task PerOrigin_TwoDirectionsOfOnePageEach_EmitNoEvent_MorePagesInOneDirectionEmitOne()
    {
        // Kassandra round 2: one read per direction (GraphDirections.Any) is no paged read.
        var origin = new OctoObjectId("0000000000000000000000d1");
        var small = AssociationEngine(new Dictionary<OctoObjectId, List<RtEntity>> { [origin] = Entities(3) }, []);

        await Paging().ReadPerOriginAsync([origin], RtEntityQueryOptions.Create(), [small, small], Signal);
        Assert.Empty(_logger.Entries);

        var large = AssociationEngine(new Dictionary<OctoObjectId, List<RtEntity>> { [origin] = Entities(1200) }, []);
        await Paging().ReadPerOriginAsync([origin], RtEntityQueryOptions.Create(), [large, small], Signal);
        var entry = Assert.Single(_logger.Entries);
        Assert.Contains(new KeyValuePair<string, object?>("TotalCount", 1203L), entry.Properties);
        Assert.Contains(new KeyValuePair<string, object?>("Pages", 4), entry.Properties);
    }

    [Fact]
    public async Task PerOrigin_Unsorted_OriginWithMorePages_IsReadAgainInRtIdOrder_OneTimeSortIsRemovedAfterwards()
    {
        // CodeRabbit round 1: without a sort the association order is not total, so skip-based pages could repeat or
        // miss a target. An origin that needs more than one page is read again from skip 0 with an rtId sort; an
        // origin that fits into one page keeps the order of its single read; the caller's options are left as given.
        var small = new OctoObjectId("0000000000000000000000e1");
        var large = new OctoObjectId("0000000000000000000000e2");
        var targets = new Dictionary<OctoObjectId, List<RtEntity>> { [small] = Entities(3), [large] = Entities(1500) };
        var options = RtEntityQueryOptions.Create();
        var sorts = new List<string>();
        var rounds = new List<(OctoObjectId[] Origins, int Skip, int Take)>();
        var engine = AssociationEngine(targets, rounds);

        var result = await Paging().ReadPerOriginAsync([small, large], options, (origins, skip, take) =>
        {
            sorts.Add(string.Join(",", options.SortOrders?.Select(s => s.AttributePath) ?? []));
            return engine(origins, skip, take);
        }, Signal);

        Assert.Equal(["", "rtId", "rtId"], sorts);
        Assert.Equal([(0, 1000), (0, 1000), (1000, 1000)], rounds.Select(r => (r.Skip, r.Take)));
        Assert.Equal([large], rounds[1].Origins);
        Assert.Equal(targets[small].Select(e => e.RtId), result[0].Items.Select(e => e.RtId));
        Assert.Equal(1500, result[1].Items.Count);
        Assert.Equal(1500, result[1].Items.Select(e => e.RtId).Distinct().Count());
        Assert.True(options.SortOrders is not { Count: > 0 }, "the added rtId sort is removed again");
    }

    [Fact]
    public async Task PerOrigin_ExactPageSize_StopsAtTheTotal()
    {
        var origin = new OctoObjectId("0000000000000000000000b1");
        var rounds = new List<(OctoObjectId[] Origins, int Skip, int Take)>();

        var result = await Paging().ReadPerOriginAsync([origin], RtEntityQueryOptions.Create(),
            AssociationEngine(new Dictionary<OctoObjectId, List<RtEntity>> { [origin] = Entities(1000) }, rounds),
            Signal);

        Assert.Equal(1000, Assert.Single(result).Items.Count);
        Assert.Single(rounds);
    }

    [Fact]
    public async Task PerOrigin_WithCallerSort_GetsTheTiebreak_WithoutSortAddsNone()
    {
        var origin = new OctoObjectId("0000000000000000000000c1");
        var engine = AssociationEngine(new Dictionary<OctoObjectId, List<RtEntity>> { [origin] = Entities(3) }, []);

        var sorted = RtEntityQueryOptions.Create().SortOrder("name", SortOrders.Ascending);
        await Paging().ReadPerOriginAsync([origin], sorted, engine, Signal);
        Assert.Equal(["name", "rtId"], sorted.SortOrders!.Select(s => s.AttributePath));

        var unsorted = RtEntityQueryOptions.Create();
        await Paging().ReadPerOriginAsync([origin], unsorted, engine, Signal);
        Assert.Null(unsorted.SortOrders);
    }

    [Fact]
    public async Task PerOrigin_MoreThanOneRound_EmitsThePagedReadEvent()
    {
        var origin = new OctoObjectId("0000000000000000000000d1");

        await Paging().ReadPerOriginAsync([origin], RtEntityQueryOptions.Create(),
            AssociationEngine(new Dictionary<OctoObjectId, List<RtEntity>> { [origin] = Entities(1500) }, []), Signal);

        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(RtReadPaging.PagedReadEvent, entry.EventId);
        Assert.Contains(new KeyValuePair<string, object?>("TotalCount", 1500L), entry.Properties);
    }

    private sealed class FakeMultipleOriginResultSet : Dictionary<RtEntityId, IResultSet<RtEntity>>,
        IMultipleOriginResultSet<RtEntity>;

    private sealed record LogEntry(LogLevel Level, EventId EventId, IReadOnlyList<KeyValuePair<string, object?>> Properties);

    private sealed class RecordingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            Entries.Add(new LogEntry(logLevel, eventId, properties.ToList()));
        }
    }
}
