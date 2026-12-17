using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.CommunityAllocation;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>
///     AB#11213 — the community member loader (AllocateCommunityEnergy@1, CommunityEnergyBalance@1,
///     PrepareMeterReadings@1) reads consumers, producers, participation periods and input anchors in pages of at
///     most MaxTake, and the association targets of periods and anchors in pages per origin: no read without take
///     or with <c>int.MaxValue</c> (event 41001), and every member with its periods and anchor as before.
/// </summary>
public class CommunityMemberLoaderPagingTests : SessionNodeTestBase
{
    private const int PerKind = 2500;
    private static readonly DateTime Open = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly CommunityModelSchema _schema = CommunityModelSchema.From(
        new AllocateCommunityEnergyNodeConfiguration { ArchiveRtId = "ec0000000000000000000a01", TargetPath = "$.allocation" });
    private readonly PagedReadRepository _store;
    private int _nextId = 100_000;

    public CommunityMemberLoaderPagingTests()
    {
        _store = new PagedReadRepository(TenantRepository);
    }

    [Fact]
    public async Task LoadAsync_ReadsEveryTypeAndEveryOriginInBoundedPages_AndKeepsEveryMember()
    {
        var consumers = PagedReadRepository.Entities(_schema.ConsumerCkTypeId, PerKind, firstId: 1);
        var producers = PagedReadRepository.Entities(_schema.ProducerCkTypeId, PerKind, firstId: 10_001);
        _store.Add(_schema.ConsumerCkTypeId, consumers);
        _store.Add(_schema.ProducerCkTypeId, producers);
        foreach (var point in consumers)
        {
            AddPeriod([point]);
            AddAnchor(point, _schema.ConsumerInputObis);
        }

        foreach (var point in producers)
        {
            AddPeriod([point]);
            AddAnchor(point, _schema.ProducerInputObis);
        }

        // One period that covers the first 1,500 consumers: its targets need two pages of their own.
        AddPeriod(consumers.Take(1500).ToList());

        var members = await CommunityMemberLoader.LoadAsync(TenantRepository, A.Fake<IOctoSession>(), _schema,
            TimeZoneInfo.Utc, A.Fake<INodeContext>(), "AllocateCommunityEnergy", PagedReadRepository.Paging(),
            "tenant");

        Assert.True(_store.EveryReadBounded,
            string.Join(", ", _store.TypeReads.Select(r => $"{r.CkTypeId} take {r.Take}")
                .Concat(_store.TargetReads.Select(r => $"{r.OriginCkTypeId} take {r.Take}"))));
        Assert.Equal(2 * PerKind, members.Count);
        Assert.All(members, m => Assert.NotNull(m.InputAnchorRtId));
        var firstConsumers = consumers.Take(1500).Select(c => c.RtId.ToString()).ToHashSet();
        Assert.All(members, m => Assert.Equal(firstConsumers.Contains(m.RtId) ? 2 : 1, m.Periods.Count));
        // Consumers and producers: 3 pages each; 5,001 periods: 6 pages; 5,000 anchors: 5 pages (the total ends it).
        Assert.Equal(3 + 3 + 6 + 5, _store.TypeReads.Count);
        // The shared period's targets were read beyond the first page.
        Assert.Contains(_store.TargetReads, r => r.OriginCkTypeId == _schema.ParticipationPeriodCkTypeId && r.Origins == 1);
    }

    private void AddPeriod(IReadOnlyList<RtEntity> points)
    {
        var period = new RtEntity(new RtCkId<CkTypeId>(_schema.ParticipationPeriodCkTypeId),
            new OctoObjectId(PagedReadRepository.Id(++_nextId)));
        var range = new RtRecord { CkRecordId = new RtCkId<CkRecordId>("Basic/TimeRange") };
        range.SetAttributeValue("From", AttributeValueTypesDto.DateTime, Open);
        period.SetAttributeValue(_schema.ParticipationTimeRangeAttribute, AttributeValueTypesDto.Record, range);
        _store.Add(_schema.ParticipationPeriodCkTypeId, [period]);
        foreach (var point in points)
        {
            _store.Link(period.RtId, point);
        }
    }

    private void AddAnchor(RtEntity point, string obis)
    {
        var anchor = new RtEntity(new RtCkId<CkTypeId>(_schema.EnergyMeasurementCkTypeId),
            new OctoObjectId(PagedReadRepository.Id(++_nextId)));
        anchor.SetAttributeValue(_schema.ObisCodeAttribute, AttributeValueTypesDto.String, obis);
        _store.Add(_schema.EnergyMeasurementCkTypeId, [anchor]);
        _store.Link(anchor.RtId, point);
    }
}
