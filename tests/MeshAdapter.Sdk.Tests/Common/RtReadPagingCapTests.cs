using System.Diagnostics.Metrics;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Common;

/// <summary>
///     AB#8911: the read cap in the node read path - the pages never sum beyond the capped take (abuse case A5), the
///     default applies to a read without take, a take above MaxResultTake is cut in Warn, Enforce refuses with
///     <c>RUNTIME_READ_UNBOUNDED</c> before anything is read, and without options the result is the full one.
/// </summary>
public sealed class RtReadPagingCapTests : IDisposable
{
    private static readonly RtCkId<CkTypeId> CkType = new("TestModel/TestType");

    private static readonly PagedReadSignal Signal =
        new("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1", "tenant", "TestModel/TestType");

    private readonly RuntimeReadGuardOptions _options = new();
    private readonly TestMeterFactory _meters = new();

    public void Dispose() => _meters.Dispose();

    private RtReadPaging Paging(int pageSize) => new(() => pageSize, NullLogger.Instance,
        RuntimeReadCapPolicy.Create(() => _options, NullLogger.Instance, _meters));

    private static List<RtEntity> Entities(int count) => Enumerable.Range(1, count)
        .Select(i => new RtEntity(CkType, new OctoObjectId(i.ToString("x24"))))
        .ToList();

    private static Func<int?, int?, bool, Task<IResultSet<RtEntity>>> Engine(List<RtEntity> all,
        List<(int? Skip, int? Take)> calls) => (skip, take, count) =>
    {
        calls.Add((skip, take));
        IEnumerable<RtEntity> items = all.Skip(skip ?? 0);
        if (take is { } t)
        {
            items = items.Take(t);
        }

        var page = items.ToList();
        return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(page, count ? all.Count : page.Count,
            null, null));
    };

    [Theory]
    [InlineData(null)]
    [InlineData(5000)]
    public async Task A5_PagesNeverSumBeyondTheCap(int? take)
    {
        // Page size 2, cap 5, 12 entities: exactly 5 come back, from 3 bounded reads.
        _options.DefaultTake = 5;
        _options.MaxResultTake = 5;
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(2).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(all.Take(5).Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.Equal(12, result.TotalCount);
        Assert.Equal(5, calls.Sum(c => c.Take));
        Assert.All(calls, c => Assert.True(c.Take <= 2));
    }

    [Fact]
    public async Task WarnWithoutOptions_ReturnsEverything()
    {
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(5).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(12, result.Items.Count());
    }

    [Fact]
    public async Task DefaultTake_AppliesToAReadWithoutTake_SkipKeepsItsMeaning()
    {
        _options.DefaultTake = 4;
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(1000).ReadAsync(3, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(all.Skip(3).Take(4).Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.Equal([((int?)3, (int?)4)], calls);
    }

    [Theory]
    [InlineData(7, 7)] // take = max: unchanged
    [InlineData(8, 7)] // take = max + 1: cut to max in Warn
    [InlineData(3, 3)]
    public async Task Warn_TakeAboveMaxResultTake_IsCut(int take, int expected)
    {
        _options.MaxResultTake = 7;
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(1000).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(all, calls),
            Signal);

        Assert.Equal(expected, result.Items.Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    [InlineData(int.MaxValue)]
    public async Task Enforce_RefusesWithTheCodedError_AndReadsNothing(int? take)
    {
        _options.Mode = "Enforce";
        _options.MaxResultTake = 7;
        var calls = new List<(int? Skip, int? Take)>();

        var error = await Assert.ThrowsAsync<RuntimeReadUnboundedException>(() =>
            Paging(1000).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(Entities(12), calls), Signal));

        Assert.Empty(calls);
        Assert.Equal(RuntimeReadUnboundedException.ErrorCode, error.Code);
        Assert.StartsWith("RUNTIME_READ_UNBOUNDED:", error.Message);
        Assert.Contains("GetRtEntitiesByType@1", error.Message);
        Assert.Contains("PipelineExecution/GetRtEntitiesByType@1", error.Message);
        Assert.Contains("TestModel/TestType", error.Message);
        Assert.Equal(take, error.Take);
        Assert.Equal(7, error.Limit);
    }

    [Fact]
    public async Task Enforce_TakeAtTheLimit_Runs()
    {
        _options.Mode = "Enforce";
        _options.MaxResultTake = 7;
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(1000).ReadAsync(null, 7, RtEntityQueryOptions.Create(),
            Engine(Entities(12), calls), Signal);

        Assert.Equal(7, result.Items.Count());
    }

    [Fact]
    public async Task Enforce_WithDefaultTake_CapsTheReadWithoutTake_InsteadOfRefusing()
    {
        _options.Mode = "Enforce";
        _options.DefaultTake = 6;
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(1000).ReadAsync(null, null, RtEntityQueryOptions.Create(),
            Engine(Entities(12), calls), Signal);

        Assert.Equal(6, result.Items.Count());
    }

    [Theory]
    [InlineData("Warn", null)]
    [InlineData("Warn", 5000)]
    [InlineData("Enforce", null)]
    [InlineData("Enforce", 5000)]
    public async Task ApplyCapFalse_NeverCutsNorRefuses_ButStillPages(string mode, int? take)
    {
        // GetRtEntitiesByWellKnownName@1: a cut result would turn the names left out into insert operations.
        _options.Mode = mode;
        _options.DefaultTake = 3;
        _options.MaxResultTake = 5;
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(4).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(all, calls), Signal,
            applyCap: false);

        Assert.Equal(all.Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.All(calls, c => Assert.True(c.Take <= 4));
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            lock (_created)
            {
                _created.Add(meter);
            }

            return meter;
        }

        public void Dispose()
        {
            lock (_created)
            {
                foreach (var meter in _created)
                {
                    meter.Dispose();
                }
            }
        }
    }
}
