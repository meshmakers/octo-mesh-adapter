using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using static MeshAdapter.Sdk.Tests.Helpers.ReplacedCreateTestSupport;

namespace MeshAdapter.Sdk.Tests.Nodes.Load;

/// <summary>
///     AB#11215 — SaveTimeRangeSeriesInArchive@1 looks up its anchors in bounded pages (no read with take
///     <c>int.MaxValue</c>, so no event 41001) and still sees every existing anchor, duplicates included: a
///     duplicate on a later page resolves to the same anchor (lowest RtId) as the former single read, and no
///     anchor is inserted for a name that exists.
/// </summary>
public class SaveTimeRangeSeriesInArchivePagedAnchorTests : SessionNodeTestBase
{
    private static readonly OctoObjectId ArchiveRtId = new("ec0000000000000000000b02");
    private static readonly DateTime WindowStart = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly ISystemContext _systemContext = A.Fake<ISystemContext>();
    private readonly List<IReadOnlyList<IEntityUpdateInfo<RtEntity>>> _writes = [];
    private readonly PagedReadRepository _store;

    public SaveTimeRangeSeriesInArchivePagedAnchorTests()
    {
        ConfigureRun(EtlContext, null);

        var tenantContext = A.Fake<ITenantContext>();
        var archiveStore = A.Fake<IArchiveRuntimeStore>();
        A.CallTo(() => _systemContext.FindTenantContextAsync(Tenant)).Returns(Task.FromResult(tenantContext));
        A.CallTo(() => tenantContext.GetStreamDataRepository()).Returns(A.Fake<IStreamDataRepository>());
        A.CallTo(() => tenantContext.GetArchiveRuntimeStore()).Returns(archiveStore);
        A.CallTo(() => archiveStore.GetAsync(ArchiveRtId)).Returns(Task.FromResult<ArchiveSnapshot?>(
            new ArchiveSnapshot(ArchiveRtId, Rt(PlainType), CkArchiveStatus.Activated, "test",
                [new CkArchiveColumnSpec("Temperature", false, false)]) { IsTimeRange = true }));
        A.CallTo(() => TenantRepository.ApplyChangesAsync(A<IOctoSession>._,
                A<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>._, A<IReadOnlyList<AssociationUpdateInfo>>._,
                A<OperationResult>._))
            .Invokes((IOctoSession _, IReadOnlyList<IEntityUpdateInfo<RtEntity>> e,
                IReadOnlyList<AssociationUpdateInfo> _, OperationResult _) => _writes.Add(e))
            .Returns(Task.CompletedTask);

        _store = new PagedReadRepository(TenantRepository);
    }

    [Fact]
    public async Task AnchorLookup_ReadsInBoundedPages_AndFindsEveryExistingAnchor()
    {
        // 2,500 anchors with MaxTake 1000: three pages.
        _store.Add(PlainType, PagedReadRepository.Entities(PlainType, 2500, configure: (e, i) =>
            e.RtWellKnownName = $"K{i}"));

        await RunAsync(Enumerable.Range(0, 2500).Select(i => $"K{i}").ToList());

        Assert.True(_store.EveryReadBounded, Describe());
        Assert.Equal(3, _store.TypeReads.Count);
        Assert.False(Inserts.Any(), "an existing anchor on a later page was not found and inserted again");
        Assert.Equal(2500, Updates.Select(u => u.RtEntity!.RtId).Distinct().Count());
    }

    [Fact]
    public async Task DuplicateAnchorOnALaterPage_ResolvesToTheLowestRtId_AsBefore()
    {
        // Filler on pages 1 and 2, then the name "DUP" twice: a higher RtId on page 2 and the lowest RtId of the
        // type on page 3. The former single read saw both and took the lowest; the paged read must as well.
        var filler = PagedReadRepository.Entities(PlainType, 1500, firstId: 100, configure: (e, i) =>
            e.RtWellKnownName = $"F{i}");
        var higher = new RtEntity(Rt(PlainType), new OctoObjectId(PagedReadRepository.Id(5000)))
            { RtWellKnownName = "DUP" };
        var lowest = new RtEntity(Rt(PlainType), new OctoObjectId(PagedReadRepository.Id(1)))
            { RtWellKnownName = "DUP" };
        _store.Add(PlainType, filler);
        _store.Add(PlainType, [higher]);
        _store.Add(PlainType, PagedReadRepository.Entities(PlainType, 600, firstId: 10000, configure: (e, i) =>
            e.RtWellKnownName = $"G{i}"));
        _store.Add(PlainType, [lowest]);

        await RunAsync(["DUP"]);

        Assert.True(_store.EveryReadBounded, Describe());
        Assert.Equal(3, _store.TypeReads.Count);
        Assert.False(Inserts.Any());
        var update = Assert.Single(Updates);
        Assert.Equal(lowest.RtId, update.RtEntity!.RtId);
    }

    private IEnumerable<IEntityUpdateInfo<RtEntity>> Inserts =>
        _writes.SelectMany(w => w).Where(u => u.ModOption == EntityModOptions.Insert);

    private IEnumerable<IEntityUpdateInfo<RtEntity>> Updates =>
        _writes.SelectMany(w => w).Where(u => u.ModOption == EntityModOptions.Update);

    private string Describe() => string.Join(", ", _store.TypeReads.Select(r => $"skip {r.Skip} take {r.Take}"));

    private async Task RunAsync(IReadOnlyList<string> keys)
    {
        var config = new SaveTimeRangeSeriesInArchiveNodeConfiguration
        {
            Path = "$.series",
            ArchiveRtId = ArchiveRtId.ToString(),
            CkTypeId = PlainType,
            ValuesProperty = "values",
            WellKnownNameFormat = "{key}",
            FromProperty = "from",
            ToProperty = "to",
            Columns = [new TimeRangeSeriesColumn { Name = "Temperature", ValueProperty = "temperature" }]
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        var series = new JsonArray(keys.Select(key => (JsonNode)new JsonObject
        {
            ["key"] = key,
            ["values"] = new JsonArray(new JsonObject
            {
                ["from"] = WindowStart.ToString("O"),
                ["to"] = WindowStart.AddHours(1).ToString("O")
            })
        }).ToArray());
        A.CallTo(() => dataContext.Get<JsonArray>("$.series")).Returns(series);

        await new SaveTimeRangeSeriesInArchiveNode(next, EtlContext, _systemContext, CkCache(),
                PagedReadRepository.Paging())
            .ProcessObjectAsync(dataContext, nodeContext);
    }
}
