using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.MeshAdapter.Nodes;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.JsonPath;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;

/// <summary>
/// Gets rt entities by type and well-known name. Without <c>take</c>, or with one above the read guard's limit, the
/// read runs in bounded pages (AB#10354, <see cref="RtReadPaging" />).
/// </summary>
[NodeConfiguration(typeof(GetRtEntitiesByWellKnownNameNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class GetRtEntitiesByWellKnownNameTypeNode(NodeDelegate next, IMeshEtlContext etlContext,
    ICkCacheService ckCacheService, RtReadPaging? paging = null) : IPipelineNode
{
    private const string NodeType = "GetRtEntitiesByWellKnownName@1";

    private readonly RtReadPaging _paging = paging ?? RtReadPaging.Default;

    /// <summary>Resolved write-back values for one source item, keyed by well-known name.</summary>
    private sealed record Resolution(
        string RtId, string CkTypeId, int ModOperation, IReadOnlyDictionary<string, object?>? Attributes);

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<GetRtEntitiesByWellKnownNameNodeConfiguration>();

        var ckTypeId = CkTypeIdHelper.ResolveRtCkTypeId(c.CkTypeId, c.CkTypeIdPath, dataContext, nodeContext);

        // Read array at the source path. Each item is expected to contain a wellKnownName
        // (resolvable via the inner WellKnownNamePath) plus other metadata; we'll write the
        // resolved RtId/CkTypeId/ModOperation back into each item.
        if (dataContext.GetKind(c.Path) != DataKind.Array || dataContext.Length(c.Path) == 0)
        {
            await next(dataContext, nodeContext);
            return;
        }

        var wellKnownNamePath = JsonNodePath.NormalizePathOrRelative(c.WellKnownNamePath);

        // Pass 1: collect the well-known names present on the source items (surface reads only).
        var names = new HashSet<string>();
        foreach (var item in dataContext.SelectMatches($"{c.Path}[*]"))
        {
            if (item.GetValue(wellKnownNamePath) is string name && !string.IsNullOrEmpty(name))
            {
                names.Add(name);
            }
        }

        var queryOptions = RtEntityQueryOptions.Create()
            .FieldIn(nameof(RtEntity.RtWellKnownName), names);

        // AB#9768: the own tenant, or the target the cross-tenant guard opened (a refusal ends the node here).
        var scope = await TenantReadScope.OpenAsync(etlContext, c.TargetTenant, c.Identity, dataContext, nodeContext);

        // AB#5028 — scoped: an ordinary read of tenant business data.
        // AB#9768: with a target, the session the guard opened under the identity proven there.
        // The session the guard opened in the target is the node's own and is disposed on every path (an open
        // transaction is aborted with it); the own tenant's session stays as before.
        using var targetSession = scope.IsCrossTenant ? await scope.OpenTargetSessionAsync() : null;
        var session = targetSession ?? await etlContext.GetSessionForAsync(c.Identity);
        session.StartTransaction();
        // AB#10354: bounded pages when take is missing or above the read guard's limit.
        // AB#8911: never limited - the read is bounded by the names collected above, and an incomplete result would turn the
        // names it left out into insert operations (duplicates on ApplyChanges).
        var r = await _paging.ReadAsync(c.Skip, c.Take, queryOptions,
            (skip, take, countTotal) => countTotal
                ? scope.Repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take)
                : scope.Repository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip, take,
                    includeTotalCount: false),
            PagedReadSignal.For(NodeType, nodeContext, scope.TenantId, ckTypeId), applyCap: false);
        await session.CommitTransactionAsync();

        // AB#7768: the attributes copied back into the items must not carry Hidden values.
        r = await scope.DropHiddenAsync(ckCacheService, r);

        // Build the resolution map keyed by well-known name. Matched entities resolve to an
        // Update; unmatched names (when GenerateInsertOperation) resolve to a freshly-id'd Insert.
        var resolutionsByName = new Dictionary<string, Resolution>(StringComparer.Ordinal);
        foreach (var rtEntity in r.Items)
        {
            if (rtEntity.RtWellKnownName == null || !names.Contains(rtEntity.RtWellKnownName))
            {
                continue;
            }

            resolutionsByName[rtEntity.RtWellKnownName] = new Resolution(
                rtEntity.RtId.ToString(),
                rtEntity.CkTypeId!.ToString(),
                (int)UpdateKind.Update,
                string.IsNullOrEmpty(c.AttributeTargetPath) ? null : rtEntity.Attributes.ToDictionary());
        }

        if (c.GenerateInsertOperation)
        {
            foreach (var name in names.Where(n => !resolutionsByName.ContainsKey(n)))
            {
                resolutionsByName[name] = new Resolution(
                    OctoObjectId.GenerateNewId().ToString(),
                    ckTypeId.ToString(),
                    (int)UpdateKind.Insert,
                    string.IsNullOrEmpty(c.AttributeTargetPath)
                        ? null
                        : new Dictionary<string, object?>());
            }
        }

        // Pass 2: write the resolved values back into each matching item. UpdateMatchesAsync
        // merges sub-context writes back to this context's overlay at each match's canonical
        // path — the path-only equivalent of the former in-place JsonObject mutation + array
        // write-back. Insert resolutions write RtId, ModOperation, CkTypeId (in that order to
        // match the former insert branch); update resolutions write RtId, CkTypeId,
        // ModOperation.
        await dataContext.UpdateMatchesAsync($"{c.Path}[*]", item =>
        {
            if (item.GetValue(wellKnownNamePath) is not string name || string.IsNullOrEmpty(name)
                || !resolutionsByName.TryGetValue(name, out var res))
            {
                return Task.CompletedTask;
            }

            if (res.ModOperation == (int)UpdateKind.Insert)
            {
                item.Set(c.RtIdTargetPath, res.RtId);
                item.Set(c.ModOperationPath, res.ModOperation);
                item.Set(c.CkTypeIdTargetPath, res.CkTypeId);
            }
            else
            {
                item.Set(c.RtIdTargetPath, res.RtId);
                item.Set(c.CkTypeIdTargetPath, res.CkTypeId);
                item.Set(c.ModOperationPath, res.ModOperation);
            }

            if (!string.IsNullOrEmpty(c.AttributeTargetPath) && res.Attributes != null)
            {
                item.Set(c.AttributeTargetPath!, res.Attributes);
            }

            return Task.CompletedTask;
        });

        await next(dataContext, nodeContext);
    }
}