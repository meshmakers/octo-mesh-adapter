using System.Globalization;

using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>
///     AB#11347: a node read without <c>take</c> that matches more entities than the limit of mode <c>Enforce</c>
///     (<c>RuntimeReadGuard:DefaultTake</c>, never above <c>MaxResultTake</c>, else <c>MaxTake</c>), or an aggregation
///     above its entity or group bound (AB#11308). The node returns nothing and the execution fails with
///     <see cref="ErrorCode" />: a result is complete or the node fails, it is never cut. A read that is refused before
///     anything is read is a <see cref="RuntimeReadUnboundedException" /> instead.
/// </summary>
public sealed class RuntimeReadLimitExceededException : PipelineExecutionException
{
    /// <summary>Stable error code.</summary>
    public const string ErrorCode = "RUNTIME_READ_LIMIT_EXCEEDED";

    private RuntimeReadLimitExceededException(PagedReadSignal signal, int limit, string found, string advice,
        Exception? inner)
        : base($"{ErrorCode}: node {signal.NodeType} at {signal.NodePath} (pipeline {PipelineId()}) reads CK type " +
               $"{signal.CkTypeId} in tenant {signal.TenantId}, but {found}; the adapter allows no more " +
               $"(RuntimeReadGuard mode Enforce) and returned nothing. {advice}", inner!)
    {
        NodeType = signal.NodeType;
        NodePath = signal.NodePath;
        TenantId = signal.TenantId;
        CkTypeId = signal.CkTypeId;
        Limit = limit;
    }

    /// <summary>A read of a CK type or of a simple query without <c>take</c>.</summary>
    internal static RuntimeReadLimitExceededException ForRead(PagedReadSignal signal, int limit, long hits) =>
        new(signal, limit, $"more than {Format(limit)} entities match (found {Format(hits)})",
            $"Narrow the filter of the node, or set take (at most {Format(limit)}) and read the result in pages with skip.",
            null) { Hits = hits };

    /// <summary>A read of association targets; the limit holds per origin.</summary>
    internal static RuntimeReadLimitExceededException ForOrigin(PagedReadSignal signal, int limit, long hits,
        string origin) =>
        new(signal, limit, $"more than {Format(limit)} targets match for origin {origin}",
            $"Narrow the field filters of the node so that at most {Format(limit)} targets of each origin match.", null)
        {
            Hits = hits,
            OriginRtId = origin
        };

    /// <summary>An aggregation the engine refused (<see cref="RuntimeAggregationLimitExceededException" />).</summary>
    internal static RuntimeReadLimitExceededException ForAggregation(PagedReadSignal signal,
        RuntimeAggregationLimitExceededException error) =>
        error.Kind == RuntimeAggregationLimitKind.Groups
            ? new RuntimeReadLimitExceededException(signal, error.Limit,
                $"the grouping yields more than {Format(error.Limit)} groups",
                "Group by attributes with fewer distinct values, or narrow the filter of the query.", error)
            : new RuntimeReadLimitExceededException(signal, error.Limit,
                $"the aggregation matches more than {Format(error.Limit)} entities",
                $"Narrow the filter of the query so that at most {Format(error.Limit)} entities match.", error);

    /// <summary>The stable error code, <see cref="ErrorCode" />.</summary>
    public string Code => ErrorCode;

    /// <summary>The node type.</summary>
    public string NodeType { get; }

    /// <summary>The node path.</summary>
    public string NodePath { get; }

    /// <summary>The tenant that was read.</summary>
    public string TenantId { get; }

    /// <summary>The CK type that was read.</summary>
    public string CkTypeId { get; }

    /// <summary>The limit.</summary>
    public int Limit { get; }

    /// <summary>How many entities were found, at least; null for an aggregation.</summary>
    public long? Hits { get; private init; }

    /// <summary>For association targets the origin above the limit.</summary>
    public string? OriginRtId { get; private init; }

    private static string PipelineId() => RuntimeReadScope.Current?.Execution?.PipelineId ?? "unknown";

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
