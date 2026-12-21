using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.MeshAdapter.Nodes.PipelineDataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;

/// <summary>
/// Gets the association targets of one or more origins, grouped by origin. Every read is bounded (AB#10354): the
/// targets are read in rounds of at most the read guard's limit per origin (<see cref="RtReadPaging" />); origins whose
/// targets are complete are not read again. The node has no take; the grouped output is the complete result.
/// </summary>
[NodeConfiguration(typeof(GetAssociationTargetsNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class GetAssociationTargetsNode(NodeDelegate next, IMeshEtlContext etlContext,
    ICkCacheService ckCacheService, RtReadPaging? paging = null) : IPipelineNode
{
    private const string NodeType = "GetAssociationTargets@1";

    private readonly RtReadPaging _paging = paging ?? RtReadPaging.Default;

    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GetAssociationTargetsNodeConfiguration>();

        var originRtIds = GetOriginRtIds(dataContext, c);
        var originCkTypeId = GetOriginCkTypeId(dataContext, c);

        var targetCkTypeId = GetTargetCkTypeId(dataContext, c);
        var graphDirection = GetGraphDirection(dataContext, c);
        var associationRoleId = GetAssociationRoleId(dataContext, c);

        if (originRtIds == null)
        {
            throw MeshAdapterPipelineExecutionException.OriginRtIdsNotSet(nodeContext);
        }

        if (originCkTypeId == null)
        {
            throw MeshAdapterPipelineExecutionException.OriginCkTypeIdNotSet(nodeContext);
        }

        if (targetCkTypeId == null)
        {
            throw MeshAdapterPipelineExecutionException.TargetCkTypeIdNotSet(nodeContext);
        }

        if (associationRoleId == null)
        {
            throw MeshAdapterPipelineExecutionException.AssociationRoleIdPathNotSet(nodeContext);
        }

        if (graphDirection == null)
        {
            throw MeshAdapterPipelineExecutionException.GraphDirectionNotSet(nodeContext);
        }

        // AB#7768: no filter on a Hidden attribute.
        await RtAttributeAccessGuard.EnsureCacheLoadedAsync(etlContext, ckCacheService);
        RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, etlContext.TenantId, nodeContext.NodePath.ToString(),
            [targetCkTypeId], (c.FieldFilters ?? []).Select(f => f.AttributePath), "field filter");
        RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, etlContext.TenantId, nodeContext.NodePath.ToString(),
            [targetCkTypeId], (c.SortOrders ?? []).Select(s => s.AttributeName), "sort order");

        if (originRtIds.Length == 0)
        {
            dataContext.Set(c.TargetPath, new List<MultipleRtEntityResultDto>(), c.DocumentMode, c.TargetValueKind,
                c.TargetValueWriteMode);
            await next(dataContext, nodeContext);
            return;
        }

        var queryOptions = RtEntityQueryOptions.Create();

        // Add field filters from the configuration
        c.FieldFilters.GetFieldFilter(dataContext, queryOptions);
        c.SortOrders.GetSortOrders(queryOptions);

        // AB#5028 — scoped: an ordinary read of tenant business data.
        using var session = await etlContext.GetSessionForAsync(c.Identity);
        session.StartTransaction();

        // AB#10354: skip/take per origin in rounds of at most the page size; exhausted origins drop out. Any is read
        // per direction (inbound, then outbound) and merged like the engine merges it: the engine's Any read returns
        // a page of each direction in one result, so a full page of one side could not be told from a short one.
        GraphDirections[] directions = graphDirection.Value == GraphDirections.Any
            ? [GraphDirections.Inbound, GraphDirections.Outbound]
            : [graphDirection.Value];
        // AB#11347: in Enforce an origin with more targets than the limit fails the node; the result is never cut.
        var result = await _paging.ReadPerOriginWithLimitAsync(originRtIds, queryOptions,
            directions.Select(direction =>
                    (Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>>)(
                        (origins, skip, take) => etlContext.TenantRepository.GetRtAssociationTargetsAsync(session,
                            origins, originCkTypeId, associationRoleId, targetCkTypeId, direction, null, queryOptions,
                            skip, take)))
                .ToList(),
            PagedReadSignal.For(NodeType, nodeContext, etlContext.TenantId, targetCkTypeId));

        if (result.Count == 0)
        {
            nodeContext.Warning("No association target found");
        }

        List<MultipleRtEntityResultDto> resultDto = new List<MultipleRtEntityResultDto>(result.Count);
        foreach (var r in result)
        {
            resultDto.Add(new MultipleRtEntityResultDto
            {
                OriginRtId = r.Origin.RtId,
                OriginCkTypeId = r.Origin.CkTypeId,
                TotalCount = r.TotalCount,
                // AB#7768: Hidden values never enter the data context.
                Items = r.Items.Select(e => RtAttributeAccessGuard.DropHidden(ckCacheService, etlContext.TenantId, e)).ToList()
            });
        }

        dataContext.Set(c.TargetPath, resultDto, c.DocumentMode, c.TargetValueKind,
            c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }

    private RtCkId<CkTypeId>? GetOriginCkTypeId(IDataContext dataContext, GetAssociationTargetsNodeConfiguration config)
    {
        if (config.OriginCkTypeId == null && config.OriginCkTypeIdPath == null)
        {
            return null;
        }

        var sourceCkTypeId = config.OriginCkTypeId ??
                             dataContext.Get<RtCkId<CkTypeId>?>(config.OriginCkTypeIdPath!);

        return sourceCkTypeId;
    }

    private RtCkId<CkAssociationRoleId>? GetAssociationRoleId(IDataContext dataContext,
        GetAssociationTargetsNodeConfiguration config)
    {
        if (config.AssociationRoleId != null)
        {
            return config.AssociationRoleId;
        }

        if (config.AssociationRoleIdPath == null)
        {
            return null;
        }

        var roleId = dataContext.Get<RtCkId<CkAssociationRoleId>>(config.AssociationRoleIdPath);
        return roleId;
    }

    private static OctoObjectId[]? GetOriginRtIds(IDataContext dataContext,
        GetAssociationTargetsNodeConfiguration config)
    {
        if (config.OriginRtId == null && config.OriginRtIdPath == null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(config.OriginRtIdPath))
        {
            // SelectMatches captures the full JSONPath dialect, including wildcards
            // (e.g. "$.items[*].rtId"). The previous Get<OctoObjectId?>(path) returned
            // only the first match, silently collapsing N-element wildcard expansions
            // to a single origin id. Same fix shape as FieldFilterExtensions (#5).
            var matches = dataContext.SelectMatches(config.OriginRtIdPath).ToList();
            if (matches.Count == 0)
            {
                return [];
            }

            // Special-case the single literal array (e.g. "$.rtIds" where the value
            // is itself a JSON array) — unwrap it into its OctoObjectId elements.
            if (matches.Count == 1 && matches[0].GetKind("$") == DataKind.Array)
            {
                var arr = matches[0].GetArray<OctoObjectId>("$");
                return arr?.Where(x => x != OctoObjectId.Empty).ToArray() ?? [];
            }

            var ids = matches
                .Select(m => m.Get<OctoObjectId?>("$"))
                .Where(id => id.HasValue && id.Value != OctoObjectId.Empty)
                .Select(id => id!.Value)
                .ToArray();
            return ids;
        }

        if (config.OriginRtId != null)
        {
            return [config.OriginRtId.Value];
        }

        return null;
    }

    private static RtCkId<CkTypeId>? GetTargetCkTypeId(IDataContext dataContext,
        GetAssociationTargetsNodeConfiguration config)
    {
        if (config.TargetCkTypeId == null && config.TargetCkTypeIdPath == null)
        {
            return null;
        }

        var targetCkTypeId = config.TargetCkTypeId ??
                             dataContext.Get<RtCkId<CkTypeId>?>(config.TargetCkTypeIdPath!);

        return targetCkTypeId;
    }

    private static GraphDirections? GetGraphDirection(IDataContext dataContext,
        GetAssociationTargetsNodeConfiguration config)
    {
        if (config.GraphDirection != null)
        {
            return Convert(config.GraphDirection);
        }

        if (config.GraphDirectionPath == null)
        {
            return null;
        }

        var updateKind =
            dataContext.Get<GraphDirectionsDto?>(config.GraphDirectionPath);
        return Convert(updateKind);
    }

    private static GraphDirections? Convert(GraphDirectionsDto? directions)
    {
        return directions switch
        {
            GraphDirectionsDto.Inbound => GraphDirections.Inbound,
            GraphDirectionsDto.Outbound => GraphDirections.Outbound,
            GraphDirectionsDto.Any => GraphDirections.Any,
            _ => null
        };
    }
}