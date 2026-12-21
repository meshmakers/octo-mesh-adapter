using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>
///     Complete reads of the SDK's own nodes through <see cref="RtReadPaging" /> (AB#11213, AB#11215). Nodes that need
///     every entity of a CK type (or every target of an association) read it in pages of at most
///     <see cref="RtReadPaging.PageSize" />, so the engine's read guard sees no unbounded read (no event 41001), and
///     still get the complete result.
///     <para>
///         These reads are never limited or refused (<c>applyCap: false</c>): the nodes have no <c>take</c> option, and an
///         incomplete result would be wrong without notice - a member missing from an allocation, a shorter backup export, or a
///         second anchor or entity created for one that was not read.
///     </para>
/// </summary>
internal static class RtReadPagingExtensions
{
    /// <summary>
    ///     Reads every entity of <paramref name="ckTypeId" /> that matches <paramref name="queryOptions" /> in bounded
    ///     pages (total order: the engine's <c>_id</c> tiebreak, or <c>rtId</c> appended to a caller sort).
    /// </summary>
    /// <param name="paging">The paging.</param>
    /// <param name="repository">The tenant repository.</param>
    /// <param name="session">The open session with a started transaction.</param>
    /// <param name="ckTypeId">The CK type.</param>
    /// <param name="queryOptions">The filter (and sort) of the read; a tiebreak may be added to its sort.</param>
    /// <param name="signal">Who reads what, for the paged-read event.</param>
    /// <returns>Every matching entity.</returns>
    public static async Task<List<RtEntity>> ReadAllByTypeAsync(this RtReadPaging paging,
        ITenantRepository repository, IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions, PagedReadSignal signal)
    {
        var result = await paging.ReadAsync(null, null, queryOptions,
            (skip, take, countTotal) => countTotal
                ? repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take)
                : repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take,
                    includeTotalCount: false),
            signal, applyCap: false);
        return result.Items.ToList();
    }

    /// <summary>
    ///     Reads every target of the given origins in one direction, in pages per origin
    ///     (<see cref="RtReadPaging.ReadPerOriginAsync(IReadOnlyCollection{OctoObjectId}, RtEntityQueryOptions, Func{IReadOnlyCollection{OctoObjectId}, int, int, Task{IMultipleOriginResultSet{RtEntity}}}, PagedReadSignal)" />,
    ///     as <c>GetAssociationTargets@1</c> does since AB#10354).
    /// </summary>
    /// <returns>The complete targets per origin, in the order of the first round.</returns>
    public static Task<IReadOnlyList<PagedOriginResult>> ReadAllAssociationTargetsAsync(this RtReadPaging paging,
        ITenantRepository repository, IOctoSession session, IReadOnlyCollection<OctoObjectId> originRtIds,
        RtCkId<CkTypeId> originCkTypeId, RtCkId<CkAssociationRoleId> roleId, RtCkId<CkTypeId> targetCkTypeId,
        GraphDirections direction, PagedReadSignal signal)
    {
        var queryOptions = RtEntityQueryOptions.Create();
        return paging.ReadPerOriginAsync(originRtIds, queryOptions,
            (origins, skip, take) => repository.GetRtAssociationTargetsAsync(session, origins, originCkTypeId, roleId,
                targetCkTypeId, direction, null, queryOptions, skip, take),
            signal);
    }
}
