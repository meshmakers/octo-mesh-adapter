using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.ExcelImport;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform.ExcelImport;

/// <summary>
///     AB#11213 — ImportFromExcel@1's well-known-name lookup reads in pages of at most MaxTake (a name filter is no
///     key list for the read guard, so the former read without take raised event 41001) and returns every match,
///     duplicates of a name included, as before.
/// </summary>
public class WellKnownNameLoaderPagingTests : SessionNodeTestBase
{
    private const string Type = "Test/Building";

    [Fact]
    public async Task LoadAsync_ReadsInBoundedPages_AndResolvesEveryName()
    {
        GivenSystemSessionIsExpected();
        var store = new PagedReadRepository(TenantRepository);
        var entities = PagedReadRepository.Entities(Type, 2500, configure: (e, i) => e.RtWellKnownName = $"N{i}");
        // A duplicate of N0 on the last page: as with the former single read, the later one wins.
        var duplicate = PagedReadRepository.Entities(Type, 1, firstId: 9000, configure: (e, _) => e.RtWellKnownName = "N0")[0];
        store.Add(Type, entities);
        store.Add(Type, [duplicate]);

        var result = await new WellKnownNameLoader(EtlContext, PagedReadRepository.Paging())
            .LoadAsync(entities.Select(e => e.RtWellKnownName!), new RtCkId<CkTypeId>(Type));

        Assert.True(store.EveryReadBounded);
        Assert.Equal(3, store.TypeReads.Count);
        Assert.Equal(2500, result.Count);
        Assert.Equal(entities[1999].RtId, result["n1999"].RtId);
        Assert.Equal(duplicate.RtId, result["n0"].RtId);
    }

    [Fact]
    public async Task LoadAsync_WithNodePath_NamesTheNodePathInThePagedReadEvent()
    {
        GivenSystemSessionIsExpected();
        var store = new PagedReadRepository(TenantRepository);
        var entities = PagedReadRepository.Entities(Type, 2500, configure: (e, i) => e.RtWellKnownName = $"N{i}");
        store.Add(Type, entities);
        var logs = new RecordingLoggerProvider();
        var paging = new RtReadPaging(() => PagedReadRepository.MaxTake, logs.CreateLogger("paging"));

        await new WellKnownNameLoader(EtlContext, paging)
            .LoadAsync(entities.Select(e => e.RtWellKnownName!), new RtCkId<CkTypeId>(Type), "pipeline/import-1");

        var entry = Assert.Single(logs.Entries);
        Assert.Contains("ImportFromExcel@1 at pipeline/import-1", entry.Message);
    }
}
