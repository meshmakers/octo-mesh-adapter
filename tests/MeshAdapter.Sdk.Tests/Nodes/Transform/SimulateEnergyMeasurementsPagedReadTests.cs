using System.Diagnostics.Metrics;
using System.Globalization;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     AB#11254 - <c>SimulateEnergyMeasurements@1</c> and <c>@2</c> read their EnergyMeasurement anchors (before: take
///     <c>int.MaxValue</c>) and the anchors' parent metering points (before: no take) in pages of at most the read
///     guard's limit, and never capped or refused: in Off, Warn and Enforce - Enforce with <c>DefaultTake</c> and
///     <c>MaxResultTake</c> below the anchor count - every anchor is simulated and the output is the same.
///     Abuse cases (work item): A1 more anchors than one page, A2 Enforce with a cap below the anchor count (pair with
///     Off), A3 the parent of an anchor on the last page is resolved, A4 no anchors means no parent read.
/// </summary>
public sealed class SimulateEnergyMeasurementsPagedReadTests : SessionNodeTestBase, IDisposable
{
    private const string EmCkTypeId = "Basic.Energy/EnergyMeasurement";
    private const string MeteringPointCkTypeId = "Basic.Energy/MeteringPoint";
    private const string ProducerCkTypeId = "EnergyCommunity/Producer";
    private const string ConsumerCkTypeId = "EnergyCommunity/Consumer";
    private const string OutputPath = "$.datapoints";
    private const string SummaryPath = "$.summary";
    private const string ConsumptionObis = "1-1:1.9.0 G.01";
    private const string ProductionObis = "1-1:2.9.0 G.01";

    /// <summary>The read guard's limit (page size) of these tests: 25 anchors need three pages.</summary>
    private const int PageSize = 10;

    private const int AnchorCount = 25;

    /// <summary>The cap of Enforce: below the anchor count, so a capped read would be refused (or cut).</summary>
    private const int Cap = 5;

    private const int SlotsPerDay = 96;

    private readonly RuntimeReadGuardOptions _options = new();
    private readonly TestMeterFactory _meters = new();
    private readonly PagedReadRepository _store;
    private readonly List<RtEntity> _anchors = [];

    public SimulateEnergyMeasurementsPagedReadTests()
    {
        _store = new PagedReadRepository(TenantRepository);
    }

    public new void Dispose()
    {
        _meters.Dispose();
        base.Dispose();
    }

    // ------------------------------------------------------------------------------------------------ @1

    [Theory]
    [InlineData("Off")]
    [InlineData("Warn")]
    [InlineData("Enforce")]
    public async Task V1_ReadsEveryAnchorInBoundedPages_AndSimulatesEveryAnchor(string mode)
    {
        // A1, A3: 25 anchors at page size 10; the last anchor (page 3) has a producer parent.
        SeedAnchors();
        SetMode(mode);

        var datapoints = await RunV1Async();

        AssertEveryReadBounded();
        Assert.Equal(3, _store.TypeReads.Count);
        Assert.Equal(AnchorCount * SlotsPerDay, datapoints.Count);
        Assert.Equal(AnchorCount, datapoints.Select(d => d.RtEntity!.RtId).Distinct().Count());

        // The parent of the anchor on the last page was read: it is simulated as PV (zero at midnight), while a
        // consumer anchor follows the load profile (positive in every slot).
        var lastAnchor = _anchors[^1].RtId;
        var midnight = datapoints.Where(d => From(d) == new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).ToList();
        Assert.Equal(0, Amount(midnight.Single(d => d.RtEntity!.RtId == lastAnchor)));
        Assert.True(Amount(midnight.Single(d => d.RtEntity!.RtId == _anchors[1].RtId)) > 0);
    }

    [Fact]
    public async Task V1_EnforceWithCapBelowTheAnchorCount_SameOutputAsOff()
    {
        // A2, pair case: the same node and data in Off and in Enforce (DefaultTake and MaxResultTake 5 < 25 anchors).
        // A capped read would be refused (RUNTIME_READ_UNBOUNDED) or cut to 5 anchors; the node's reads are neither.
        SeedAnchors();
        SetMode("Off");
        var off = Normalise(await RunV1Async());

        SetMode("Enforce");
        var enforce = Normalise(await RunV1Async());

        AssertEveryReadBounded();
        Assert.Equal(AnchorCount * SlotsPerDay, off.Count);
        Assert.Equal(off, enforce);
    }

    [Fact]
    public async Task V1_NoAnchors_NoParentRead_EmptyOutput()
    {
        // A4.
        SetMode("Enforce");

        var datapoints = await RunV1Async();

        Assert.Empty(datapoints);
        Assert.Single(_store.TypeReads);
        Assert.Empty(_store.TargetReads);
        AssertEveryReadBounded();
    }

    // ------------------------------------------------------------------------------------------------ @2

    [Theory]
    [InlineData("Off")]
    [InlineData("Warn")]
    [InlineData("Enforce")]
    public async Task V2_ReadsEveryAnchorInBoundedPages_AndSimulatesEveryAnchor(string mode)
    {
        // A1, A3: every anchor needs its parent (an anchor without one is skipped), so a parent read cut at the first
        // page would show up as skipped anchors; the producer on the last page is simulated as producer.
        SeedAnchors();
        SetMode(mode);

        var (datapoints, summary) = await RunV2Async();

        AssertEveryReadBounded();
        Assert.Equal(3, _store.TypeReads.Count);
        Assert.Equal(AnchorCount, summary.AnchorsTotal);
        Assert.Equal(AnchorCount, summary.AnchorsSimulated);
        Assert.Empty(summary.AnchorsSkipped);
        Assert.Equal(AnchorCount * SlotsPerDay, datapoints.Count);
        Assert.Contains(ProductionObis, summary.EnergyKWhByObisCode.Keys);
        Assert.Equal(ProductionObis, datapoints.First(d => d.RtEntity!.RtId == _anchors[^1].RtId).RtEntity!
            .GetAttributeStringValueOrDefault("ObisCode", string.Empty));
    }

    [Fact]
    public async Task V2_EnforceWithCapBelowTheAnchorCount_SameOutputAsOff()
    {
        // A2, pair case for @2.
        SeedAnchors();
        SetMode("Off");
        var (offPoints, offSummary) = await RunV2Async();

        SetMode("Enforce");
        var (enforcePoints, enforceSummary) = await RunV2Async();

        AssertEveryReadBounded();
        Assert.Equal(AnchorCount, offSummary.AnchorsSimulated);
        Assert.Equal(offSummary.AnchorsSimulated, enforceSummary.AnchorsSimulated);
        Assert.Equal(offSummary.EnergyKWhByObisCode, enforceSummary.EnergyKWhByObisCode);
        Assert.Equal(Normalise(offPoints), Normalise(enforcePoints));
    }

    [Fact]
    public async Task V2_NoAnchors_NoParentRead()
    {
        // A4.
        SetMode("Enforce");

        var (datapoints, summary) = await RunV2Async();

        Assert.Empty(datapoints);
        Assert.Equal(0, summary.AnchorsTotal);
        Assert.Empty(_store.TargetReads);
        AssertEveryReadBounded();
    }

    // -------------------------------------------------------------------------------------------- helpers

    private RtReadPaging Paging() => new(() => PageSize, NullLogger.Instance,
        RuntimeReadCapPolicy.Create(() => _options, NullLogger.Instance, _meters));

    private void SetMode(string mode)
    {
        _options.Mode = mode;
        _options.MaxTake = PageSize;
        _options.DefaultTake = mode == "Off" ? null : Cap;
        _options.MaxResultTake = mode == "Off" ? null : Cap;
    }

    /// <summary>Every read the node sent has a take between 1 and the page size - never null or int.MaxValue.</summary>
    private void AssertEveryReadBounded()
    {
        var reads = _store.TypeReads.Select(r => $"type skip {r.Skip} take {r.Take?.ToString() ?? "null"}")
            .Concat(_store.TargetReads.Select(r => $"targets skip {r.Skip} take {r.Take?.ToString() ?? "null"}"))
            .ToList();
        Assert.True(_store.TypeReads.All(r => r.Take is > 0 and <= PageSize) &&
                    _store.TargetReads.All(r => r.Take is > 0 and <= PageSize), string.Join(", ", reads));
    }

    /// <summary>
    ///     25 anchors with ascending RtIds; anchor i has a producer parent when i % 5 == 4 (the last anchor, i = 24,
    ///     is one), else a consumer parent. Both parent kinds carry what @2 needs to simulate them.
    /// </summary>
    private void SeedAnchors()
    {
        for (var i = 0; i < AnchorCount; i++)
        {
            var producer = i % 5 == 4;
            var em = new RtEntity(new RtCkId<CkTypeId>(EmCkTypeId), new OctoObjectId(PagedReadRepository.Id(i + 1)))
            {
                RtWellKnownName = $"EM-{i}"
            };
            em.SetAttributeValue("ObisCode", AttributeValueTypesDto.String,
                producer ? ProductionObis : ConsumptionObis);

            var parent = new RtEntity(new RtCkId<CkTypeId>(producer ? ProducerCkTypeId : ConsumerCkTypeId),
                new OctoObjectId(PagedReadRepository.Id(1000 + i)));
            parent.SetAttributeValue("MeteringPointNumber", AttributeValueTypesDto.String,
                $"AT00999800000000000000000000{i:D5}");
            parent.SetAttributeValue("MeteringDataSource", AttributeValueTypesDto.Enum, 1);
            if (producer)
            {
                parent.SetAttributeValue("EnergyProductionCapacity", AttributeValueTypesDto.Double, 5.0);
                parent.SetAttributeValue("ProductionType", AttributeValueTypesDto.Enum, 1);
            }
            else
            {
                parent.SetAttributeValue("EnergyConsumption", AttributeValueTypesDto.Double, 3500.0);
                parent.SetAttributeValue("LoadProfile", AttributeValueTypesDto.Enum, 0);
            }

            _anchors.Add(em);
            _store.Link(em.RtId, parent);
        }

        _store.Add(EmCkTypeId, _anchors);
    }

    private async Task<List<EntityUpdateInfo<RtEntity>>> RunV1Async()
    {
        var config = new SimulateEnergyMeasurementsNodeConfiguration
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            NumDays = 1,
            EnergyMeasurementCkTypeId = EmCkTypeId,
            TimeRangeCkRecordId = "Basic/TimeRange",
            AmountCkRecordId = "Basic/Amount",
            ParentAssociationRoleId = "System/ParentChild",
            MeteringPointCkTypeId = MeteringPointCkTypeId,
            ProducerCkTypeId = ProducerCkTypeId,
            EntityUpdatesOutputPath = OutputPath
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        List<EntityUpdateInfo<RtEntity>>? captured = null;
        A.CallTo(() => dataContext.Set(OutputPath, A<List<EntityUpdateInfo<RtEntity>>>._,
                A<DocumentModes>._, A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes(call => captured = call.Arguments.Get<List<EntityUpdateInfo<RtEntity>>>(1));

        await new SimulateEnergyMeasurementsNode(next, EtlContext, Paging()).ProcessObjectAsync(dataContext,
            nodeContext);

        Assert.NotNull(captured);
        return captured!;
    }

    private async Task<(List<EntityUpdateInfo<RtEntity>> Datapoints, SimulateEnergyMeasurementsSummary Summary)>
        RunV2Async()
    {
        var config = new SimulateEnergyMeasurementsV2NodeConfiguration
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            NumDays = 1,
            EnergyMeasurementCkTypeId = EmCkTypeId,
            TimeRangeCkRecordId = "Basic/TimeRange",
            AmountCkRecordId = "Basic/Amount",
            ParentAssociationRoleId = "System/ParentChild",
            MeteringPointCkTypeId = MeteringPointCkTypeId,
            ProducerCkTypeId = ProducerCkTypeId,
            EntityUpdatesOutputPath = OutputPath,
            SummaryOutputPath = SummaryPath
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        List<EntityUpdateInfo<RtEntity>>? datapoints = null;
        SimulateEnergyMeasurementsSummary? summary = null;
        A.CallTo(() => dataContext.Set(OutputPath, A<List<EntityUpdateInfo<RtEntity>>>._,
                A<DocumentModes>._, A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes(call => datapoints = call.Arguments.Get<List<EntityUpdateInfo<RtEntity>>>(1));
        A.CallTo(() => dataContext.Set(SummaryPath, A<SimulateEnergyMeasurementsSummary>._,
                A<DocumentModes>._, A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes(call => summary = call.Arguments.Get<SimulateEnergyMeasurementsSummary>(1));

        await new SimulateEnergyMeasurementsV2Node(next, EtlContext, Paging()).ProcessObjectAsync(dataContext,
            nodeContext);

        Assert.NotNull(datapoints);
        Assert.NotNull(summary);
        return (datapoints!, summary!);
    }

    /// <summary>The datapoints without their change time (DateTime.UtcNow): anchor, slot start and amount.</summary>
    private static List<string> Normalise(IEnumerable<EntityUpdateInfo<RtEntity>> datapoints) => datapoints
        .Select(d => string.Create(CultureInfo.InvariantCulture,
            $"{d.RtEntity!.RtId}|{From(d):O}|{Amount(d):R}"))
        .ToList();

    private static DateTime From(EntityUpdateInfo<RtEntity> info)
    {
        var timeRange = (RtRecord)info.RtEntity!.Attributes["TimeRange"]!;
        return Convert.ToDateTime(timeRange.Attributes["From"], CultureInfo.InvariantCulture);
    }

    private static double Amount(EntityUpdateInfo<RtEntity> info)
    {
        var amount = (RtRecord)info.RtEntity!.Attributes["Amount"]!;
        return Convert.ToDouble(amount.Attributes["Value"], CultureInfo.InvariantCulture);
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

                _created.Clear();
            }
        }
    }
}
