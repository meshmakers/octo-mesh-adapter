using System.Diagnostics.Metrics;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Common;

/// <summary>
///     AB#8911, AB#11347: the limits in the node read path - a read without take is complete up to the limit and fails
///     above it, after at most one entity more; Warn changes no result; Enforce refuses with
///     <c>RUNTIME_READ_UNBOUNDED</c> before anything is read; the reads that must stay complete are never judged. A
///     missing policy in Enforce refuses, and an unbindable section no longer fails every read through the page size.
/// </summary>
public sealed class RtReadPagingCapTests : IDisposable
{
    private static readonly RtCkId<CkTypeId> CkType = new("TestModel/TestType");

    private static readonly PagedReadSignal Signal =
        new("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1", "tenant", "TestModel/TestType");

    private readonly RuntimeReadGuardOptions _options = new();
    private readonly TestMeterFactory _meters = new();

    public void Dispose() => _meters.Dispose();

    private RtReadPaging Paging(int pageSize, Microsoft.Extensions.Logging.ILogger? policyLogger = null) => new(
        () => pageSize, NullLogger.Instance,
        RuntimeReadCapPolicy.Create(() => _options, policyLogger ?? NullLogger.Instance, _meters));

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
    [InlineData(5, 3)] // 2 + 2 + 1: complete
    [InlineData(6, 1)] // the total of the first page decides
    public async Task A5_Enforce_PagesNeverGoBeyondOneEntityAboveTheLimit(int entities, int reads)
    {
        _options.Mode = "Enforce";
        _options.DefaultTake = 5;
        _options.MaxResultTake = 5;
        var all = Entities(entities);
        var calls = new List<(int? Skip, int? Take)>();

        async Task<IResultSet<RtEntity>> Read() =>
            await Paging(2).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        if (entities <= 5)
        {
            var result = await Read();
            Assert.Equal(all.Select(e => e.RtId), result.Items.Select(e => e.RtId));
            Assert.Equal(entities, result.TotalCount);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RuntimeReadLimitExceededException>(Read);
            Assert.Equal(RuntimeReadLimitExceededException.ErrorCode, error.Code);
            Assert.Equal((5, 6L), (error.Limit, error.Hits));
        }

        Assert.Equal(reads, calls.Count);
        Assert.All(calls, c => Assert.True(c.Take <= 2));
    }

    [Fact]
    public async Task Enforce_ATotalThatIsTooLow_NeverHidesTheOverrun()
    {
        _options.Mode = "Enforce";
        _options.DefaultTake = 5;
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();
        var engine = Engine(all, calls);

        await Assert.ThrowsAsync<RuntimeReadLimitExceededException>(() => Paging(2).ReadAsync<RtEntity>(null,
            null, RtEntityQueryOptions.Create(),
            async (skip, take, count) => new ResultSet<RtEntity>((await engine(skip, take, count)).Items, 0, null, null),
            Signal));

        Assert.Equal(6, calls.Sum(c => c.Take));
    }

    [Fact]
    public async Task TheError_NamesTheReadAndSaysWhatToDo()
    {
        _options.Mode = "Enforce";
        _options.DefaultTake = 5;
        using var execution = Meshmakers.Octo.Runtime.Contracts.Repositories.RuntimeReadScope.BeginExecution(
            new Meshmakers.Octo.Runtime.Contracts.Repositories.RuntimeReadExecution("tenant", "pipeline-1", null, null,
                "exec-1"));

        var error = await Assert.ThrowsAsync<RuntimeReadLimitExceededException>(() =>
            Paging(1000).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(6), []), Signal));

        Assert.Equal("RUNTIME_READ_LIMIT_EXCEEDED: node GetRtEntitiesByType@1 at " +
                     "PipelineExecution/GetRtEntitiesByType@1 (pipeline pipeline-1) reads CK type TestModel/TestType in " +
                     "tenant tenant, but more than 5 entities match (found 6); the adapter allows no more " +
                     "(RuntimeReadGuard mode Enforce) and returned nothing. Narrow the filter of the node, or set take " +
                     "(at most 5) and read the result in pages with skip.", error.Message);
    }

    [Theory]
    // entities, take, DefaultTake, MaxResultTake, event (0: none), hits after skip 1
    [InlineData(4, null, 3, 9, 41009)]
    [InlineData(5, null, 3, 9, 41007)]
    [InlineData(5, 10, 3, 9, 41005)]
    [InlineData(5, null, null, null, 41008)]
    public async Task Warn_JudgesTheReadWithItsHits_OnceAndUnchanged(int entities, int? take, int? defaultTake,
        int? maxResultTake, int eventId)
    {
        _options.DefaultTake = defaultTake;
        _options.MaxResultTake = maxResultTake;
        using var logs = new RecordingLoggerProvider();
        var all = Entities(entities);

        var result = await Paging(2, logs.CreateLogger("policy")).ReadAsync(1, take, RtEntityQueryOptions.Create(),
            Engine(all, []), Signal);

        Assert.Equal(all.Skip(1).Select(e => e.RtId), result.Items.Select(e => e.RtId));
        var entry = Assert.Single(logs.Entries);
        Assert.Equal(eventId, entry.EventId.Id);
        Assert.Contains(new KeyValuePair<string, object?>("Hits", entities - 1L), entry.Properties);
    }

    [Fact]
    public async Task WarnWithoutOptions_ReturnsEverything()
    {
        var all = Entities(12);
        var calls = new List<(int? Skip, int? Take)>();

        var result = await Paging(5).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(12, result.Items.Count());
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(3)]
    public async Task Warn_KeepsTheTakeOfTheAuthor(int take)
    {
        _options.MaxResultTake = 7;

        var result = await Paging(1000).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(Entities(12), []),
            Signal);

        Assert.Equal(take, result.Items.Count());
    }

    /// <summary>
    ///     Adapters of two versions run side by side on the same settings. An adapter compiled before AB#11347 takes
    ///     <c>decision.Take</c> for <c>Capped</c>, fails for <c>Refused</c> and otherwise keeps its take. On this engine
    ///     and in Warn it returns what the current adapter returns, whatever the planned limits are. (With its own older
    ///     engine package it still cuts once a limit is set; that is why the limits wait for the last adapter.)
    /// </summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, 3, 9)]
    [InlineData(null, 3, null)]
    [InlineData(null, null, 3)]
    [InlineData(10, 3, 5)]
    [InlineData(4, 3, 5)]
    public async Task Warn_AnOlderAdapterAndThisOne_ReadTheSame_OnTheSameSettings(int? take, int? defaultTake,
        int? maxResultTake)
    {
        _options.DefaultTake = defaultTake;
        _options.MaxResultTake = maxResultTake;
        var all = Entities(12);
        var expected = all.Take(take ?? int.MaxValue).Select(e => e.RtId).ToList();

        var current = await Paging(2).ReadAsync(null, take, RtEntityQueryOptions.Create(), Engine(all, []), Signal);

        var decision = RuntimeReadCapPolicy.Create(() => _options, NullLogger.Instance, _meters)
            .Apply(Signal.TenantId, Signal.CkTypeId, Signal.NodeType, Signal.NodePath, take);
        var olderTake = decision.Outcome switch
        {
            RuntimeReadCapOutcome.Refused => throw new InvalidOperationException("refused in Warn"),
            RuntimeReadCapOutcome.Capped => decision.Take,
            _ => take
        };
        var older = await new RtReadPaging(() => 2, NullLogger.Instance).ReadAsync(null, olderTake,
            RtEntityQueryOptions.Create(), Engine(all, []), Signal);

        Assert.Equal(expected, current.Items.Select(e => e.RtId));
        Assert.Equal(expected, older.Items.Select(e => e.RtId));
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

    [Theory]
    [InlineData("Warn", null)]
    [InlineData("Warn", 5000)]
    [InlineData("Enforce", null)]
    [InlineData("Enforce", 5000)]
    public async Task ApplyCapFalse_NeverCutsNorRefuses_ButStillPages(string mode, int? take)
    {
        // GetRtEntitiesByWellKnownName@1: an incomplete result would turn the names left out into insert operations.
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

    [Fact]
    public void PublicConstructor_KeepsTheThreeParameterSignature_ForCompiledCallers()
    {
        // A compiled adapter built against an earlier SDK binds this exact signature; an optional fourth parameter
        // alone would change it (MissingMethodException at run time).
        var ctor = typeof(RtReadPaging).GetConstructor([
            typeof(Microsoft.Extensions.Options.IOptionsMonitor<RuntimeReadGuardOptions>),
            typeof(Microsoft.Extensions.Logging.ILogger<RtReadPaging>), typeof(RuntimeReadCapPolicy)
        ]);

        Assert.NotNull(ctor);
        Assert.True(ctor.IsPublic);
    }

    // ---- Missing policy, unbindable section, bounded DefaultTake ----

    [Fact]
    public async Task Enforce_DefaultTakeAboveMaxTake_WithoutMaxResultTake_AnOmittedTakeIsLimitedToMaxTake()
    {
        // MaxTake 5, DefaultTake 8, no MaxResultTake: an omitted take may match at most 5 (as an explicit take may
        // ask for), an explicit take of 8 is refused.
        _options.Mode = "Enforce";
        _options.MaxTake = 5;
        _options.DefaultTake = 8;
        var all = Entities(5);

        var result = await Paging(2).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, []), Signal);

        Assert.Equal(all.Select(e => e.RtId), result.Items.Select(e => e.RtId));
        Assert.Equal(5, (await Assert.ThrowsAsync<RuntimeReadLimitExceededException>(() =>
            Paging(2).ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(6), []), Signal))).Limit);
        var refused = await Assert.ThrowsAsync<RuntimeReadUnboundedException>(() =>
            Paging(2).ReadAsync(null, 8, RtEntityQueryOptions.Create(), Engine(all, []), Signal));
        Assert.Equal(5, refused.Limit);
    }

    // Warnings and errors only: the paged-read information event 41101 is not part of these checks.
    private static List<RecordedLogEntry> Problems(RecordingLoggerProvider logs) =>
        logs.Entries.Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning).ToList();

    private RtReadPaging PagingWithoutPolicy(int pageSize, RecordingLoggerProvider logs,
        Func<RuntimeReadGuardOptions>? options = null, Dictionary<string, string?>? raw = null) =>
        new(() => pageSize, logs.CreateLogger("RtReadPaging"), null, options ?? (() => _options),
            raw is null ? null : key => raw.GetValueOrDefault(key));

    [Theory]
    [InlineData(null)]
    [InlineData(6)]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    public async Task MissingPolicy_Enforce_RefusesReadsWithoutTakeOrAboveThePageSize(int? take)
    {
        _options.Mode = "Enforce";
        using var logs = new RecordingLoggerProvider();
        var calls = new List<(int? Skip, int? Take)>();

        var error = await Assert.ThrowsAsync<RuntimeReadUnboundedException>(() =>
            PagingWithoutPolicy(5, logs).ReadAsync(null, take, RtEntityQueryOptions.Create(),
                Engine(Entities(12), calls), Signal));

        Assert.Empty(calls);
        Assert.Equal(5, error.Limit);
        var logged = Assert.Single(Problems(logs));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, logged.Level);
        Assert.Contains("did not register the read cap", logged.Message);
    }

    [Fact]
    public async Task MissingPolicy_Enforce_RunsATakeWithinThePageSize_AndLogsTheErrorOnce()
    {
        _options.Mode = "enforce";
        using var logs = new RecordingLoggerProvider();
        var paging = PagingWithoutPolicy(5, logs);

        for (var i = 0; i < 3; i++)
        {
            var result = await paging.ReadAsync(null, 5, RtEntityQueryOptions.Create(), Engine(Entities(12), []),
                Signal);
            Assert.Equal(5, result.Items.Count());
        }

        Assert.Single(Problems(logs));
    }

    [Fact]
    public async Task MissingPolicy_UnbindableSection_RawModeEnforce_Refuses()
    {
        using var logs = new RecordingLoggerProvider();
        var paging = PagingWithoutPolicy(5, logs, () => throw new InvalidOperationException("DefaultTake '250.5'"),
            new Dictionary<string, string?> { ["Mode"] = "Enforce" });

        await Assert.ThrowsAsync<RuntimeReadUnboundedException>(() =>
            paging.ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(12), []), Signal));
    }

    [Fact]
    public async Task MissingPolicy_WarnWithCaps_WarnsOnce_AndTheReadIsUnchanged()
    {
        _options.DefaultTake = 3;
        using var logs = new RecordingLoggerProvider();
        var paging = PagingWithoutPolicy(5, logs);

        for (var i = 0; i < 2; i++)
        {
            var result = await paging.ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(Entities(12), []),
                Signal);
            Assert.Equal(12, result.Items.Count());
        }

        var logged = Assert.Single(Problems(logs));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, logged.Level);
    }

    [Fact]
    public async Task MissingPolicy_WarnWithoutCaps_OrWithoutOptions_ChangesNothing_AndLogsNothing()
    {
        using var logs = new RecordingLoggerProvider();

        var withOptions = await PagingWithoutPolicy(5, logs).ReadAsync(null, null, RtEntityQueryOptions.Create(),
            Engine(Entities(12), []), Signal);
        var withoutOptions = await new RtReadPaging(() => 5, logs.CreateLogger("x")).ReadAsync(null, null,
            RtEntityQueryOptions.Create(), Engine(Entities(12), []), Signal);

        Assert.Equal(12, withOptions.Items.Count());
        Assert.Equal(12, withoutOptions.Items.Count());
        Assert.Empty(Problems(logs));
    }

    [Fact]
    public async Task UnbindableSection_InWarn_NoLongerFailsTheRead_PagesWithTheDefault()
    {
        // The bug of PageSize read options.CurrentValue without a catch, so an unbindable section failed
        // every node read, also in Warn. Now the page size is the default 1000 and the read returns everything.
        var monitor = FakeItEasy.A.Fake<Microsoft.Extensions.Options.IOptionsMonitor<RuntimeReadGuardOptions>>();
        FakeItEasy.A.CallTo(() => monitor.CurrentValue)
            .Throws(_ => new InvalidOperationException("Failed to convert configuration value 'abc'"));
        var paging = new RtReadPaging(monitor, NullLogger<RtReadPaging>.Instance,
            RuntimeReadCapPolicy.Create(() => monitor.CurrentValue, NullLogger.Instance, _meters));
        var all = Entities(2500);
        var calls = new List<(int? Skip, int? Take)>();

        Assert.Equal(RuntimeReadGuardOptions.DefaultMaxTake, paging.PageSize);
        var result = await paging.ReadAsync(null, null, RtEntityQueryOptions.Create(), Engine(all, calls), Signal);

        Assert.Equal(2500, result.Items.Count());
        Assert.Equal([(0, 1000), (1000, 1000), (2000, 1000)], calls);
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
