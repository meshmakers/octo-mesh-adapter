using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.ExcelImport;

/// <summary>
/// Loads well-known names from the repository.
/// </summary>
/// <param name="etlContext">The ETL context to use for loading.</param>
/// <param name="paging">The bounded paging of the read (AB#11213); the default page size when null.</param>
internal class WellKnownNameLoader(IMeshEtlContext etlContext, RtReadPaging? paging = null) : IWellKnownNameLoader
{
    private const string NodeType = "ImportFromExcel@1";

    private readonly RtReadPaging _paging = paging ?? RtReadPaging.Default;

    public Task<IDictionary<string, RtEntity>> LoadAsync(
        IEnumerable<string> wellKnownNames,
        RtCkId<CkTypeId> rtCkTypeId) => LoadAsync(wellKnownNames, rtCkTypeId, string.Empty);

    public async Task<IDictionary<string, RtEntity>> LoadAsync(
        IEnumerable<string> wellKnownNames,
        RtCkId<CkTypeId> rtCkTypeId,
        string nodePath)
    {
        var queryOptions = RtEntityQueryOptions.Create()
            .FieldIn(nameof(RtEntity.RtWellKnownName), wellKnownNames);

        // AB#5028 — SYSTEM by decision, and SYNCHRONOUS (the second of only two such call sites):
        // this is ImportFromExcel@1's lookup of the entities the import links against, so it must
        // resolve the same set the import writes. Scoped, an existing entity the identity cannot see
        // would be re-created as a duplicate instead of being reused.
        using var session = etlContext.GetSystemSession();
        session.StartTransaction();
        // AB#11213: bounded pages (no 41001), never capped - a name filter is no key list for the read
        // guard, and well-known names can have duplicates, so "take = number of names" could cut one off.
        var entities = await _paging.ReadAllByTypeAsync(etlContext.TenantRepository, session, rtCkTypeId,
            queryOptions,
            new PagedReadSignal(NodeType, nodePath, etlContext.TenantId, rtCkTypeId.ToString()));

        await session.CommitTransactionAsync();

        var result = new Dictionary<string, RtEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var rtEntity in entities)
        {
            if (rtEntity.RtWellKnownName != null)
            {
                result[rtEntity.RtWellKnownName.Trim().ToLower()] = rtEntity;
            }
        }

        return result;
    }
}
