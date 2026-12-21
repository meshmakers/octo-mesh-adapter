using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Helpers;

/// <summary>
///     AB#11213 / AB#11215: an in-memory world behind a faked <see cref="ITenantRepository" /> that honours skip and
///     take on both overloads of <c>GetRtEntitiesByTypeAsync</c> and on the multiple-origin
///     <c>GetRtAssociationTargetsAsync</c>, and records every read with its take. A node that reads a whole type
///     without take gets everything in one read (and the test sees a take of null); a node that pages gets one slice
///     per read. Filters are not evaluated: every entity of the type is a match.
/// </summary>
public sealed class PagedReadRepository
{
    /// <summary>The read guard's limit in the tests: <c>RuntimeReadGuard:MaxTake</c> = 1000.</summary>
    public const int MaxTake = 1000;

    private readonly Dictionary<string, List<RtEntity>> _byType = new(StringComparer.Ordinal);
    private readonly Dictionary<OctoObjectId, List<RtEntity>> _targets = new();

    public PagedReadRepository(ITenantRepository repository)
    {
        A.CallTo(() => repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions _, int? skip, int? take) =>
                Task.FromResult(Slice(type, skip, take)));
        A.CallTo(() => repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._, A<bool>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions _, int? skip, int? take,
                bool _) => Task.FromResult(Slice(type, skip, take)));
        A.CallTo(() => repository.GetRtAssociationTargetsAsync(A<IOctoSession>._,
                A<IEnumerable<OctoObjectId>>._, A<RtCkId<CkTypeId>>._, A<RtCkId<CkAssociationRoleId>>._,
                A<RtCkId<CkTypeId>>._, A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(call => Task.FromResult(Targets(
                call.GetArgument<IEnumerable<OctoObjectId>>(1)!.ToList(),
                call.GetArgument<RtCkId<CkTypeId>>(2)!, call.GetArgument<int?>(8), call.GetArgument<int?>(9))));
    }

    /// <summary>Every by-type read: CK type, skip and take.</summary>
    public List<(string CkTypeId, int? Skip, int? Take)> TypeReads { get; } = [];

    /// <summary>Every multiple-origin target read: origin type, number of origins, skip and take per origin.</summary>
    public List<(string OriginCkTypeId, int Origins, int? Skip, int? Take)> TargetReads { get; } = [];

    /// <summary>A paging with the test's <see cref="MaxTake" /> as page size.</summary>
    public static RtReadPaging Paging() => new(() => MaxTake, NullLogger.Instance);

    /// <summary>Adds entities of a type, in read order.</summary>
    public void Add(string ckTypeId, IEnumerable<RtEntity> entities)
    {
        if (!_byType.TryGetValue(ckTypeId, out var list))
        {
            _byType[ckTypeId] = list = [];
        }

        list.AddRange(entities);
    }

    /// <summary>Links an origin to a target (an outbound association).</summary>
    public void Link(OctoObjectId origin, RtEntity target)
    {
        if (!_targets.TryGetValue(origin, out var list))
        {
            _targets[origin] = list = [];
        }

        list.Add(target);
    }

    /// <summary>True when every read the node sent had a take of at least 1 and at most <see cref="MaxTake" />.</summary>
    public bool EveryReadBounded =>
        TypeReads.All(r => r.Take is > 0 and <= MaxTake) && TargetReads.All(r => r.Take is > 0 and <= MaxTake);

    /// <summary>Builds <paramref name="count" /> entities of a type with ascending RtIds.</summary>
    public static List<RtEntity> Entities(string ckTypeId, int count, int firstId = 1,
        Action<RtEntity, int>? configure = null)
    {
        var result = new List<RtEntity>(count);
        for (var i = 0; i < count; i++)
        {
            var entity = new RtEntity(new RtCkId<CkTypeId>(ckTypeId), new OctoObjectId(Id(firstId + i)));
            configure?.Invoke(entity, i);
            result.Add(entity);
        }

        return result;
    }

    /// <summary>A 24-digit hex RtId from a number.</summary>
    public static string Id(int n) => n.ToString("x24");

    private IResultSet<RtEntity> Slice(RtCkId<CkTypeId> type, int? skip, int? take)
    {
        TypeReads.Add((type.ToString(), skip, take));
        var all = _byType.TryGetValue(type.ToString(), out var list) ? list : [];
        var items = all.Skip(skip ?? 0).Take(take is { } t and >= 0 ? t : int.MaxValue).ToList();
        return new ResultSet<RtEntity>(items, all.Count, null, null);
    }

    private IMultipleOriginResultSet<RtEntity> Targets(List<OctoObjectId> origins, RtCkId<CkTypeId> originType,
        int? skip, int? take)
    {
        TargetReads.Add((originType.ToString(), origins.Count, skip, take));
        var pairs = origins
            .Where(_targets.ContainsKey)
            .Select(origin =>
            {
                var all = _targets[origin];
                var items = all.Skip(skip ?? 0).Take(take is { } t and >= 0 ? t : int.MaxValue).ToList();
                return new KeyValuePair<RtEntityId, IResultSet<RtEntity>>(new RtEntityId(originType, origin),
                    new ResultSet<RtEntity>(items, all.Count, null, null));
            })
            .ToList();
        var multi = A.Fake<IMultipleOriginResultSet<RtEntity>>();
        A.CallTo(() => multi.GetEnumerator()).ReturnsLazily(() => pairs.GetEnumerator());
        return multi;
    }
}
