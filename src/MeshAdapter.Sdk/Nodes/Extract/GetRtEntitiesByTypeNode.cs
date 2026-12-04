using System.Globalization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;

/// <summary>
/// Gets rt entities by type, or - with <c>ckInterfaceId</c> (AB#6933) - the entities of all types that implement a
/// CK interface through the engine's one shared interface query (<c>GetRtEntitiesByInterfaceAsync</c>); the node
/// itself contains no expansion, fan-out or merge. A read by type without <c>take</c>, or with one above the read
/// guard's limit, is read in bounded pages (AB#10354, <see cref="RtReadPaging" />).
/// </summary>
[NodeConfiguration(typeof(GetRtEntitiesByTypeNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class GetRtEntitiesByTypeNode(NodeDelegate next, IMeshEtlContext etlContext, ICkCacheService ckCacheService,
    RtReadPaging? paging = null)
    : IPipelineNode
{
    private const string NodeType = "GetRtEntitiesByType@1";

    private readonly RtReadPaging _paging = paging ?? RtReadPaging.Default;

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GetRtEntitiesByTypeNodeConfiguration>();

        // Everything that can be decided from the configuration is decided before a session is opened.
        if (c.CkInterfaceId == null && c.CkTypeId == null && c.CkTypeIdPath == null)
        {
            var node = nodeContext.NodePath.ToString();
            throw Invalid(RtEntitySelectionReasons.CkTypeOrCkInterfaceRequired, node,
                $"[{node}]: CkTypeId is not set. Please set ckTypeId or ckTypeIdPath, or ckInterfaceId to select by CK interface.");
        }

        // AB#9771: several child tenants, each opened by the cross-tenant guard; the result names the source tenant of
        // every item.
        if (c.TargetTenants != null)
        {
            var consolidated = await MultiTenantRead.ReadAsync(etlContext, c.TargetTenant, c.TargetTenants,
                c.Identity, dataContext, nodeContext, s => ReadAsync(s, c, dataContext, nodeContext));
            dataContext.Set(c.TargetPath, consolidated, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);
            await next(dataContext, nodeContext);
            return;
        }

        // AB#9768: the own tenant, or the target the cross-tenant guard opened (a refusal ends the node here).
        var scope = await TenantReadScope.OpenAsync(etlContext, c.TargetTenant, c.Identity, dataContext, nodeContext);

        var r = await ReadAsync(scope, c, dataContext, nodeContext);

        dataContext.Set(c.TargetPath, r, c.DocumentMode, c.TargetValueKind, c.TargetValueWriteMode);

        await next(dataContext, nodeContext);
    }

    /// <summary>
    /// Reads the selection from one tenant: the own one or one the cross-tenant guard opened. Hidden attributes are
    /// checked and dropped with the CK model of that tenant.
    /// </summary>
    private async Task<IResultSet<RtEntity>> ReadAsync(TenantReadScope scope, GetRtEntitiesByTypeNodeConfiguration c,
        IDataContext dataContext, INodeContext nodeContext)
    {
        Func<IOctoSession, Task<IResultSet<RtEntity>>> query;
        var queryOptions = RtEntityQueryOptions.Create();
        if (c.CkInterfaceId != null)
        {
            // AB#6933: the interface variant is ONE call of the engine's shared method; the node expands, fans out
            // and merges nothing itself. Filters and sort orders are translated exactly as for the type variant, the
            // security filter lives in the engine method and acts on the session of the node's identity.
            var ckInterfaceId = ValidateInterfaceSelection(c, nodeContext, out var skip, out var take);
            // AB#7768: no filter or sort on a Hidden attribute of any implementing type.
            await scope.EnsureCacheLoadedAsync(ckCacheService);
            var implementingTypes =
                RtAttributeAccessGuard.TypesOfInterface(ckCacheService, scope.TenantId, ckInterfaceId);
            RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, scope.TenantId,
                nodeContext.NodePath.ToString(), implementingTypes,
                (c.FieldFilters ?? []).Select(f => f.AttributePath), "field filter");
            RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, scope.TenantId,
                nodeContext.NodePath.ToString(), implementingTypes,
                (c.SortOrders ?? []).Select(s => s.AttributeName), "sort order");
            c.FieldFilters.GetFieldFilter(dataContext, queryOptions);
            c.SortOrders.GetSortOrders(queryOptions);
            query = async session =>
            {
                try
                {
                    // The count is always requested so that the output has the shape of the type variant (TotalCount).
                    var result = await scope.Repository.GetRtEntitiesByInterfaceAsync(session, ckInterfaceId,
                        queryOptions, skip, take, includeTotalCount: true);
                    return new ResultSet<RtEntity>(result.Items, result.TotalCount ?? result.Items.Count, null, null);
                }
                catch (InterfaceQueryException e)
                {
                    throw ToSelectionException(nodeContext, e);
                }
            };
        }
        else
        {
            var ckTypeId = CkTypeIdHelper.ResolveRtCkTypeId(c.CkTypeId, c.CkTypeIdPath, dataContext, nodeContext);
            // AB#7768: no filter or sort on a Hidden attribute.
            await scope.EnsureCacheLoadedAsync(ckCacheService);
            RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, scope.TenantId,
                nodeContext.NodePath.ToString(), [ckTypeId],
                (c.FieldFilters ?? []).Select(f => f.AttributePath), "field filter");
            RtAttributeAccessGuard.EnsureNotHidden(ckCacheService, scope.TenantId,
                nodeContext.NodePath.ToString(), [ckTypeId],
                (c.SortOrders ?? []).Select(s => s.AttributeName), "sort order");
            c.FieldFilters.GetFieldFilter(dataContext, queryOptions);
            c.SortOrders.GetSortOrders(queryOptions);
            // AB#10354: without take (or above the read guard's limit) the type is read in bounded pages; a take at
            // or below the page size is the single read as before.
            var signal = PagedReadSignal.For(NodeType, nodeContext, scope.TenantId, ckTypeId);
            query = session => _paging.ReadAsync(c.Skip, c.Take, queryOptions,
                (skip, take, countTotal) => countTotal
                    ? scope.Repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take)
                    : scope.Repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take,
                        includeTotalCount: false),
                signal);
        }

        // AB#5028 — scoped: an ordinary read of tenant business data. AB#9768: with a target, the session the guard
        // opened under the identity proven there (never this node's own session).
        // The session the guard opened in the target is the node's own and is disposed on every path (an open
        // transaction is aborted with it); the own tenant's session stays as before.
        using var targetSession = scope.IsCrossTenant ? await scope.OpenTargetSessionAsync() : null;
        var session = targetSession ?? await etlContext.GetSessionForAsync(c.Identity);
        session.StartTransaction();
        IResultSet<RtEntity> r;
        try
        {
            r = await query(session);
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }

        // AB#7768: Hidden values never enter the data context.
        return await scope.DropHiddenAsync(ckCacheService, r);
    }

    private static RtCkId<CkInterfaceId> ValidateInterfaceSelection(GetRtEntitiesByTypeNodeConfiguration c,
        INodeContext nodeContext, out int skip, out int take)
    {
        var node = nodeContext.NodePath.ToString();

        if (c.CkTypeId != null || c.CkTypeIdPath != null)
        {
            throw Invalid(RtEntitySelectionReasons.CkTypeAndCkInterfaceBothSet, node,
                $"[{node}]: ckInterfaceId cannot be combined with ckTypeId or ckTypeIdPath; set exactly one.");
        }

        RtCkId<CkInterfaceId> ckInterfaceId;
        try
        {
            if (string.IsNullOrWhiteSpace(c.CkInterfaceId))
            {
                throw new ArgumentException("empty");
            }

            ckInterfaceId = new RtCkId<CkInterfaceId>(c.CkInterfaceId);
        }
        catch (ArgumentException)
        {
            throw Invalid(RtEntitySelectionReasons.CkInterfaceIdInvalid, node,
                $"[{node}]: ckInterfaceId '{c.CkInterfaceId}' is not a valid CK interface id (expected <model>/<interface>-<version>, e.g. System/Named-1).",
                ("ckInterfaceId", c.CkInterfaceId!));
        }

        skip = c.Skip ?? 0;
        if (c.Take == null)
        {
            throw Invalid(RtEntitySelectionReasons.TakeRequiredForInterface, node,
                $"[{node}]: take is required when ckInterfaceId is set (skip defaults to 0, skip + take at most {RtInterfaceQueryLimits.MaxSkipPlusTake}).");
        }

        take = c.Take.Value;
        if (skip < 0 || take < 0)
        {
            throw Invalid(RtEntitySelectionReasons.PagingNegative, node,
                $"[{node}]: skip and take must not be negative.",
                ("skip", skip.ToString(CultureInfo.InvariantCulture)),
                ("take", take.ToString(CultureInfo.InvariantCulture)));
        }

        return ckInterfaceId;
    }

    private static RtEntitySelectionException Invalid(string reason, string node, string message,
        params (string Name, string Value)[] parameters)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.Ordinal) { ["node"] = node };
        foreach (var (name, value) in parameters)
        {
            dictionary[name] = value;
        }

        return new RtEntitySelectionException(RtEntitySelectionCodes.NodeConfigurationInvalid, reason, null,
            dictionary, message);
    }

    /// <summary>The engine's refusal reaches the pipeline run with its number, reason token and parameters unchanged.</summary>
    private static RtEntitySelectionException ToSelectionException(INodeContext nodeContext,
        InterfaceQueryException e)
    {
        return new RtEntitySelectionException(RtEntitySelectionCodes.InterfaceQuery, e.Reason, e.MessageNumber,
            e.Parameters, $"[{nodeContext.NodePath}]: {e.Message}", e);
    }
}
